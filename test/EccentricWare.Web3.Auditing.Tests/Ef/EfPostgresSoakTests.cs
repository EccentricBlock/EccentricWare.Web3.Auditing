using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// The soak run: writers and far more readers than the reader admits, for a fixed time, on the durable fixture and on <b>one</b>
/// connection pool that is only just large enough by the sizing rule (the read limit plus the writer's <c>MaxConcurrentWrites</c>
/// below the pool size). A host is told to give reads a factory of their own; sharing one here is what puts the rule to the test.
/// It runs twice: with the writer's strict durability check off, the default, and on.
/// </summary>
/// <remarks>
/// <para>
/// It asserts that no invariant was broken: every write is ACCEPTED by default and COMMITTED with the strict durability check, as
/// new or as a duplicate retry (the server is durable, no durable commit is asserted and no fault is injected, so any other status
/// is a violation), no read returns
/// a row of another scope, a changed row or the same row twice in a walk, no walk passes over a row acknowledged before it began, no acknowledged write is missing, and the table holds one row for each
/// event written and nothing else. It never asserts a time or a rate: throughput, service times, allocation, refusals and
/// autovacuum are only written to the test output.
/// </para>
/// <para>
/// Short reads give their connections back quickly, so a flood alone makes a write wait longer and does not make it fail, whatever
/// the read limit. The run therefore starts by holding every admitted read on its open connection while writes go through, and only
/// then lets the reads run.
/// </para>
/// </remarks>
[TestClass]
[TestCategory(PostgresFixture.Category)]
public sealed class EfPostgresSoakTests
{
    private const int Scopes = 4;
    private const int ItemsPerOperation = 10;

    // The events of a scope that a time walk's range holds: they are observed a millisecond apart.
    private const int EventsPerTimeRange = 2_000;
    private const int Writers = 8;
    private const int Readers = 32;
    private const int MaxConcurrentWrites = 4;
    private const int MaxConcurrentReads = EfAuditReaderOptions.DefaultMaxConcurrentReads;
    private const int MaxWaitingReads = 8;

    // The smallest pool the sizing rule allows.
    private const int PoolSize = MaxConcurrentReads + MaxConcurrentWrites + 1;

    // One event in this many is written twice at once, so the duplicate's resolution read runs under load too.
    private const int DuplicateEvery = 10;
    private const int WritesWhileReadsAreHeld = 200;
    private const int Capacity = 4_000_000;
    private const int ViolationsThatStopTheRun = 20;

    // Longer than the server's default autovacuum_naptime of one minute, so that autovacuum has had a turn.
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(90);

    private static readonly DateTimeOffset Base = EventSpec.Observed;

    private readonly ulong[] _fingerprints = new ulong[Capacity];

    // Zero until a write is acknowledged, then its place in the order of acknowledgement.
    private readonly int[] _acknowledged = new int[Capacity];
    private readonly int[] _continued = new int[Enum.GetValues<Query>().Length];
    private readonly ConcurrentQueue<string> _violations = new();
    private readonly ConcurrentDictionary<(AuditReceiptStatus, AuditReceiptReason), int> _receipts = new();
    private readonly ConcurrentDictionary<(Query, AuditReadStatus), int> _reads = new();
    private readonly ConcurrentQueue<List<long>> _writeTimes = new();
    private readonly ConcurrentQueue<List<long>[]> _readTimes = new();
    private readonly string[] _scopes = new string[Scopes];
    private int _acknowledgements;
    private int _issued;
    private int _violationCount;

    // What every stored write is answered with under the run's settings.
    private AuditReceiptStatus _stored;

    private enum Query
    {
        PointRow,
        PointEvent,
        OperationRows,
        OperationEvents,
        TimeRows,
        TimeEvents,
    }

    private bool Broken => Volatile.Read(ref _violationCount) >= ViolationsThatStopTheRun;

    [TestMethod]
    [TestCategory(PostgresFixture.HeavyCategory)]
    [Timeout(600_000)]
    [DataRow(false, DisplayName = "the default write path")]
    [DataRow(true, DisplayName = "the strict durability check")]
    public async Task SaturatingReadersOnTheWritersPool_BreakNoWriteReceiptScopeOrRowInvariant(bool strictDurabilityCheck)
    {
        PostgresFixture.RequireHeavy();
        _stored = strictDurabilityCheck ? AuditReceiptStatus.Committed : AuditReceiptStatus.Accepted;
        CancellationToken ct = TestContext!.CancellationToken;
        PostgresServer server = await PostgresFixture.Durable.ServerAsync(ct);

        // A database of the run's own: the table is checked whole, and the other run writes one too.
        await using PostgresScope pg = await PostgresFixture.Durable.EmptyScopeAsync(ct);
        await AuditSqlScripts.ApplyToPostgresAsync(pg.ConnectionString, AuditSqlScripts.Read(AuditSqlScripts.PostgresPath), ct);
        for (int i = 0; i < Scopes; i++)
        {
            _scopes[i] = string.Create(CultureInfo.InvariantCulture, $"{pg.Scope}-{i}");
        }

        // One data source is one pool, whatever the number of factories over it.
        await using NpgsqlDataSource pool = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(pg.ConnectionString) { MaxPoolSize = PoolSize }.ConnectionString);
        HeldConnections held = new();
        EfAuditWriter<AuditTestContext> writer = new(Factory(pool), new EfAuditWriterOptions { MaxConcurrentWrites = MaxConcurrentWrites, StrictDurabilityCheck = strictDurabilityCheck });
        EfAuditReader<AuditTestContext> reader = new(
            Factory(pool, held),
            new EfAuditReaderOptions
            {
                MaxConcurrentReads = MaxConcurrentReads,
                MaxWaitingReads = MaxWaitingReads,

                // Far longer than a connection is waited for, so that a held read does not give up and make room.
                ReadTimeout = TimeSpan.FromSeconds(EfAuditReaderOptions.LargestTimeoutSeconds),
            });
        string loadBefore = LoadAverage();

        using CancellationTokenSource stopReading = new();
        Task[] readers = [.. Enumerable.Range(0, Readers).Select(seed => ReadUntilAsync(reader, seed, stopReading.Token))];
        int heldAtTheFirstWrite, heldAfterTheLast, peakWhileHeld;
        TimeSpan elapsed;
        long allocated, writesBefore, readsBefore, refusedBefore;
        try
        {
            Stopwatch waiting = Stopwatch.StartNew();
            while ((held.Now < MaxConcurrentReads || Reads(AuditReadStatus.Saturated) == 0) && !Broken)
            {
                Assert.IsLessThan(TimeSpan.FromMinutes(1), waiting.Elapsed, "the readers never filled the reader");
                await Task.Delay(10, ct);
            }

            heldAtTheFirstWrite = held.Now;
            int remaining = WritesWhileReadsAreHeld;
            await Task.WhenAll(Enumerable.Range(0, Writers).Select(_ => WriteWhileAsync(writer, () => Interlocked.Decrement(ref remaining) >= 0)));
            heldAfterTheLast = held.Now;
            peakWhileHeld = held.Peak;
            held.Release();

            writesBefore = Writes();
            readsBefore = Reads(AuditReadStatus.Success);
            refusedBefore = Reads(AuditReadStatus.Saturated);
            _writeTimes.Clear();
            long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            Stopwatch clock = Stopwatch.StartNew();
            await Task.WhenAll(Enumerable.Range(0, Writers).Select(_ => WriteWhileAsync(writer, () => clock.Elapsed < Duration)));
            elapsed = clock.Elapsed;
            allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        }
        finally
        {
            held.Release();
            await stopReading.CancelAsync();
            await Task.WhenAll(readers);
        }

        long writes = Writes() - writesBefore;
        long reads = Reads(AuditReadStatus.Success) - readsBefore;
        long refused = Reads(AuditReadStatus.Saturated) - refusedBefore;
        int rows = await CheckTheTableAsync(pool, ct);
        List<string> vacuum = await pg.QueryAsync(
            "SELECT n_live_tup, n_dead_tup, n_tup_ins, n_ins_since_vacuum, autovacuum_count, autoanalyze_count, vacuum_count, " +
            "analyze_count, pg_total_relation_size(relid) FROM pg_stat_user_tables WHERE relname = 'web3_audit_events'",
            ct);
        List<string> autovacuum = await pg.QueryAsync(
            "SELECT name || '=' || setting FROM pg_settings WHERE name IN ('autovacuum', 'autovacuum_naptime', " +
            "'autovacuum_vacuum_insert_threshold', 'autovacuum_vacuum_insert_scale_factor', 'autovacuum_analyze_threshold', " +
            "'autovacuum_analyze_scale_factor') ORDER BY name",
            ct);

        Report($"image: {PostgresServer.Image}");
        Report("server: " + string.Join(", ", new[] { "server_version", "fsync", "full_page_writes", "synchronous_commit", "shared_buffers", "max_connections", "max_wal_size", "wal_sync_method" }.Select(n => n + "=" + server.Settings[n])));
        Report($"container limits: memory {PostgresServer.MemoryLimitBytes} bytes, shared memory {PostgresServer.SharedMemoryBytes} bytes, no CPU limit");
        Report($"client: {RuntimeInformation.FrameworkDescription}, {RuntimeInformation.OSArchitecture}, {Environment.ProcessorCount} logical processors, server GC {System.Runtime.GCSettings.IsServerGC}");
        Report($"load average (1, 5, 15 minutes): {loadBefore} at the start, {LoadAverage()} at the end");
        Report($"settings: pool {PoolSize} shared by reads and writes; MaxConcurrentWrites {MaxConcurrentWrites}, {Writers} writing callers, StrictDurabilityCheck {strictDurabilityCheck}, writer timeouts at their defaults; MaxConcurrentReads {MaxConcurrentReads}, MaxWaitingReads {MaxWaitingReads}, {Readers} reading callers that wait 1 ms after a refusal; {Scopes} scopes; one event in {DuplicateEvery} written twice at once");
        Report($"first, with every admitted read held on its connection ({heldAtTheFirstWrite} held before the first write, {heldAfterTheLast} after the last): {WritesWhileReadsAreHeld} events written");
        Report($"timed part: {Number(elapsed.TotalSeconds)} s");
        Report($"writes: {writes} calls, {Number(writes / elapsed.TotalSeconds)} a second");
        Report($"reads: {reads} successful calls, {Number(reads / elapsed.TotalSeconds)} a second; {refused} refused as Saturated, {Number(100.0 * refused / Math.Max(1, refused + reads))}% of calls");
        Report($"allocated by the whole test process (the harness and its row checks included) in the timed part: {allocated} bytes, {allocated / Math.Max(1, writes + reads)} for each admitted call");
        Report("receipts (whole run): " + string.Join(", ", _receipts.OrderBy(r => r.Key).Select(r => $"{r.Key.Item1}/{r.Key.Item2} {r.Value}")));
        Report("read statuses (whole run): " + string.Join(", ", _reads.OrderBy(r => r.Key).Select(r => $"{r.Key.Item1} {r.Key.Item2} {r.Value}")));
        Report("service times in ms, closed loop, p50 / p95 / p99 / max:");
        Report("  write (timed part): " + Percentiles(_writeTimes.SelectMany(t => t)));
        foreach (Query query in Enum.GetValues<Query>())
        {
            Report($"  {query} page (whole run, refusals left out; the reads held at the start set the max): " + Percentiles(_readTimes.SelectMany(t => t[(int)query])));
        }

        Report($"table: {rows} rows for {_issued} events written");
        Report("pg_stat_user_tables (live, dead, inserted, inserted since vacuum, autovacuums, autoanalyzes, vacuums, analyzes, total bytes): " + string.Join("; ", vacuum));
        Report("autovacuum settings: " + string.Join(", ", autovacuum));
        Report($"invariant violations: {_violationCount}");

        Assert.AreEqual(0, _violationCount, "invariant violations, the first of them:\n" + string.Join('\n', _violations));
        Assert.AreEqual(MaxConcurrentReads, peakWhileHeld, "while the reads were held, the connections they held did not stop at the read limit");
        Assert.AreEqual(MaxConcurrentReads, heldAfterTheLast, "the held reads let go before the writes were done");
        // The reads that were held or waiting when the timed part began finish inside it, so they alone would not show this.
        Assert.IsGreaterThan(MaxConcurrentReads + MaxWaitingReads, reads, "no read was admitted in the timed part");
        Assert.IsGreaterThan(0, refused, "no read was refused in the timed part, so the reader was never full then");
        Assert.IsGreaterThan(0, _receipts.GetValueOrDefault((_stored, AuditReceiptReason.DuplicateRetry)), "no resolution read ran");
        foreach (Query query in Enum.GetValues<Query>())
        {
            Assert.IsGreaterThan(0, _reads.GetValueOrDefault((query, AuditReadStatus.Success)), $"{query} never succeeded");
            if (query is not (Query.PointRow or Query.PointEvent))
            {
                Assert.IsGreaterThan(0, _continued[(int)query], $"{query} never followed a continuation");
            }
        }
    }

    private static PooledDbContextFactory<AuditTestContext> Factory(NpgsqlDataSource pool, IInterceptor? interceptor = null)
    {
        DbContextOptionsBuilder<AuditTestContext> builder = new();
        builder.UseNpgsql(pool);
        if (interceptor is not null)
        {
            builder.AddInterceptors(interceptor);
        }

        return new PooledDbContextFactory<AuditTestContext>(builder.Options);
    }

    // The event with this number. Every scope uses the same event and operation IDs, and the producer names the scope, so a row of
    // another scope is a different row even when its keys are the ones asked for.
    private Web3AuditEvent Event(int number)
    {
        int scope = number % Scopes, sequence = number / Scopes;
        return (EventSpec.Decision() with
        {
            Scope = _scopes[scope],
            Producer = Producer(scope),
            EventId = EventId(sequence),
            OperationId = OperationId(sequence / ItemsPerOperation),
            ItemOrdinal = sequence % ItemsPerOperation,
            ObservedAt = Base.AddMilliseconds(sequence),
        }).Build();
    }

    private static string Producer(int scope) => string.Create(CultureInfo.InvariantCulture, $"soak.scope-{scope}");

    private static string EventId(int sequence) => string.Create(CultureInfo.InvariantCulture, $"evt-{sequence:D8}");

    private static string OperationId(int operation) => string.Create(CultureInfo.InvariantCulture, $"op-{operation:D7}");

    private void Violation(string what)
    {
        if (Interlocked.Increment(ref _violationCount) <= 20)
        {
            _violations.Enqueue(what);
        }
    }

    // ---- writes ----

    private async Task WriteWhileAsync(EfAuditWriter<AuditTestContext> writer, Func<bool> more)
    {
        await Task.Yield();
        List<long> times = [];
        _writeTimes.Enqueue(times);
        while (!Broken && more())
        {
            int number = Interlocked.Increment(ref _issued) - 1;
            if (number >= Capacity)
            {
                Violation("the run wrote more events than it has room to check");
                return;
            }

            Web3AuditEvent entry = Event(number);
            Volatile.Write(ref _fingerprints[number], entry.ContentFingerprint);
            bool twice = number % DuplicateEvery == 0;
            Task<AuditReceipt> first = WriteOneAsync(writer, entry, times);
            Task<AuditReceipt>? second = twice ? WriteOneAsync(writer, entry, times) : null;
            AuditReceipt[] receipts = second is null ? [await first] : await Task.WhenAll(first, second);

            int retained = receipts.Count(r => r?.Status == _stored && r.Reason == AuditReceiptReason.Retained);
            int duplicates = receipts.Count(r => r?.Status == _stored && r.Reason == AuditReceiptReason.DuplicateRetry);
            if (retained != 1 || duplicates != receipts.Length - 1)
            {
                Violation($"writer receipts of event {number}: " + string.Join(", ", receipts.Select(r => r is null ? "none" : $"{r.Status}/{r.Reason}")));
            }
            else
            {
                Volatile.Write(ref _acknowledged[number], Interlocked.Increment(ref _acknowledgements));
            }
        }
    }

    private async Task<AuditReceipt> WriteOneAsync(EfAuditWriter<AuditTestContext> writer, Web3AuditEvent entry, List<long> times)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);
            lock (times)
            {
                times.Add(Stopwatch.GetTimestamp() - started);
            }

            _receipts.AddOrUpdate((receipt.Status, receipt.Reason), 1, static (_, n) => n + 1);
            return receipt;
        }
        catch (Exception ex)
        {
            Violation($"a write threw {ex.GetType().Name}");
            return null!;
        }
    }

    private long Writes() => _receipts.Values.Sum(n => (long)n);

    // ---- reads ----

    private long Reads(AuditReadStatus status) => _reads.Where(r => r.Key.Item2 == status).Sum(r => (long)r.Value);

    private async Task ReadUntilAsync(EfAuditReader<AuditTestContext> reader, int seed, CancellationToken stop)
    {
        await Task.Yield();
        Random random = new(seed);
        List<long>[] times = [.. Enum.GetValues<Query>().Select(_ => new List<long>())];
        _readTimes.Enqueue(times);
        while (!stop.IsCancellationRequested && !Broken)
        {
            Query query = (Query)random.Next(Enum.GetValues<Query>().Length);
            try
            {
                if (!await ReadOnceAsync(reader, query, random, times[(int)query]))
                {
                    await Task.Delay(1, CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                Violation($"{query} threw {ex.GetType().Name}");
            }
        }
    }

    // One point read, or one walk of up to four pages. False when the reader refused it.
    private async Task<bool> ReadOnceAsync(EfAuditReader<AuditTestContext> reader, Query query, Random random, List<long> times)
    {
        int issued = Math.Min(Volatile.Read(ref _issued), Capacity);
        int number = issued == 0 ? 0 : random.Next(issued);
        bool written = issued > 0 && Volatile.Read(ref _acknowledged[number]) != 0;
        int scope = number % Scopes, sequence = number / Scopes;
        string scopeName = _scopes[scope], eventId = EventId(sequence), operation = OperationId(sequence / ItemsPerOperation);
        DateTimeOffset from = Base.AddMilliseconds(sequence), to = from.AddMilliseconds(EventsPerTimeRange);
        bool byOperation = query is Query.OperationRows or Query.OperationEvents;
        int pageSize = byOperation ? 3 : random.Next(1, 101);

        // A walk passes over no event of what was asked that was acknowledged before it began. It starts at `first` and ends before
        // `end`. Four pages of three hold a whole operation; a time walk starts at the event sought.
        int first = byOperation ? sequence - (sequence % ItemsPerOperation) : sequence;
        int end = first + (byOperation ? ItemsPerOperation : EventsPerTimeRange);
        int before = Volatile.Read(ref _acknowledgements);
        string? cursor = null;
        int last = -1;
        for (int pages = 0; pages < 4; pages++)
        {
            long started = Stopwatch.GetTimestamp();
            AuditReadStatus status;
            string? next;
            int count;
            if (query is Query.PointRow or Query.OperationRows or Query.TimeRows)
            {
                using AuditRowPage page = query switch
                {
                    Query.PointRow => await reader.ReadRowAsync(scopeName, eventId),
                    Query.OperationRows => await reader.ReadRowsByOperationAsync(scopeName, operation, pageSize, cursor),
                    _ => await reader.ReadRowsByTimeAsync(scopeName, from, to, pageSize, cursor),
                };
                // A refused page has no contents to read.
                status = page.Status;
                (next, count) = status == AuditReadStatus.Success ? (page.NextCursor, page.Count) : (null, 0);
                Took(status, times, started);
                for (int i = 0; i < count; i++)
                {
                    AuditRow row = page[i];
                    CheckRow(query, scope, row.GetEventId(), row.GetProducer(), row.GetOperationId(), row.ItemOrdinal, row.ObservedAt, row.ContentFingerprint, sequence, first, before, ref last);
                }
            }
            else
            {
                AuditEventPage page = query switch
                {
                    Query.PointEvent => await reader.ReadEventAsync(scopeName, eventId),
                    Query.OperationEvents => await reader.ReadEventsByOperationAsync(scopeName, operation, pageSize, cursor),
                    _ => await reader.ReadEventsByTimeAsync(scopeName, from, to, pageSize, cursor),
                };
                status = page.Status;
                (next, count) = status == AuditReadStatus.Success ? (page.NextCursor, page.Events.Length) : (null, 0);
                Took(status, times, started);
                IEnumerable<Web3AuditEvent> events = status == AuditReadStatus.Success ? page.Events : [];
                foreach (Web3AuditEvent e in events)
                {
                    if (!string.Equals(e.Scope, scopeName, StringComparison.Ordinal))
                    {
                        Violation($"{query} of scope {scope} returned an event of another scope");
                    }

                    CheckRow(query, scope, e.EventId, e.Producer, e.OperationId, e.ItemOrdinal, e.ObservedAt, e.ContentFingerprint, sequence, first, before, ref last);
                }
            }

            _reads.AddOrUpdate((query, status), 1, static (_, n) => n + 1);
            if (status == AuditReadStatus.Saturated)
            {
                return false;
            }

            // A timeout is a matter of time, so it is counted and not asserted. Every other status is a failure no fault explains.
            if (status != AuditReadStatus.Success)
            {
                if (status != AuditReadStatus.Timeout)
                {
                    Violation($"{query} returned {status}");
                }

                return true;
            }

            if (query is Query.PointRow or Query.PointEvent)
            {
                if (written && count != 1)
                {
                    Violation($"{query}: event {number} was acknowledged before the read and {count} rows came back");
                }

                return true;
            }

            if (cursor is not null && count > 0)
            {
                Interlocked.Increment(ref _continued[(int)query]);
            }

            if (next is null)
            {
                // The walk is over, so nothing of what was asked may be left behind it.
                CheckPassedOver(query, scope, Math.Max(first, last + 1), end, before);
                return true;
            }

            cursor = next;
        }

        // Four pages and more to come: the event sought, at least, must be behind the walk.
        CheckPassedOver(query, scope, Math.Max(first, last + 1), sequence + 1, before);
        return true;
    }

    private static void Took(AuditReadStatus status, List<long> times, long started)
    {
        if (status != AuditReadStatus.Saturated)
        {
            times.Add(Stopwatch.GetTimestamp() - started);
        }
    }

    // A returned row must be the row written under its keys in the scope asked for, inside what was asked, and after the row before
    // it, which in both walked orders means a higher sequence number.
    private void CheckRow(
        Query query, int scope, string eventId, string producer, string operationId, int item, DateTimeOffset observedAt, ulong fingerprint,
        int asked, int first, int before, ref int last)
    {
        int sequence = (int)(observedAt - Base).TotalMilliseconds;
        if (producer != Producer(scope) || eventId != EventId(sequence) || operationId != OperationId(sequence / ItemsPerOperation)
            || item != sequence % ItemsPerOperation || fingerprint != Volatile.Read(ref _fingerprints[(sequence * Scopes) + scope]))
        {
            Violation($"{query} of scope {scope} returned a row that was not written to it under those keys: {eventId} of {producer}");
        }

        bool inside = query switch
        {
            Query.PointRow or Query.PointEvent => sequence == asked,
            Query.OperationRows or Query.OperationEvents => sequence / ItemsPerOperation == asked / ItemsPerOperation,
            _ => sequence >= asked && sequence < asked + EventsPerTimeRange,
        };
        if (!inside)
        {
            Violation($"{query} returned {eventId}, outside what was asked");
        }
        else
        {
            CheckPassedOver(query, scope, Math.Max(first, last + 1), sequence, before);
        }

        if (sequence <= last)
        {
            Violation($"{query} returned {eventId} twice or out of order in one walk");
        }

        last = sequence;
    }

    // The events from `from` up to `to`, which the walk has gone past without returning them.
    private void CheckPassedOver(Query query, int scope, int from, int to, int before)
    {
        for (int sequence = from; sequence < to; sequence++)
        {
            long number = ((long)sequence * Scopes) + scope;
            int at = number < Capacity ? Volatile.Read(ref _acknowledged[number]) : 0;
            if (at != 0 && at <= before)
            {
                Violation($"{query} of scope {scope} passed over {EventId(sequence)}, acknowledged before the walk began");
            }
        }
    }

    // ---- the table ----

    // Read directly, past the reader: one row for each event written, under its own scope and with its own record, and no other.
    private async Task<int> CheckTheTableAsync(NpgsqlDataSource pool, CancellationToken ct)
    {
        Dictionary<string, int> scopes = new(StringComparer.Ordinal);
        for (int i = 0; i < Scopes; i++)
        {
            scopes.Add(_scopes[i], i);
        }

        int issued = Math.Min(_issued, Capacity), rows = 0;
        bool[] seen = new bool[issued];
        await using NpgsqlCommand command = pool.CreateCommand("SELECT scope, event_id, record FROM web3_audit_events");
        command.CommandTimeout = 300;
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            rows++;
            string eventId = reader.GetString(1);
            if (!scopes.TryGetValue(reader.GetString(0), out int scope)
                || !int.TryParse(eventId.AsSpan(Math.Min(4, eventId.Length)), NumberStyles.None, CultureInfo.InvariantCulture, out int sequence)
                || eventId != EventId(sequence) || (((long)sequence * Scopes) + scope) >= issued)
            {
                Violation($"the table holds a row that was never written: {eventId}");
                continue;
            }

            int number = (sequence * Scopes) + scope;
            if (seen[number])
            {
                Violation($"the table holds a duplicate row for event {number}");
            }

            seen[number] = true;
            if (reader.GetString(2) != ReferenceEncoder.Encode(Event(number)))
            {
                Violation($"the stored record of event {number} is not the one written");
            }
        }

        for (int number = 0; number < issued; number++)
        {
            if (_acknowledged[number] != 0 && !seen[number])
            {
                Violation($"event {number} was acknowledged and is not in the table");
            }
        }

        return rows;
    }

    // ---- the report ----

    private void Report(string line) => TestContext!.WriteLine("soak| " + line);

    private static string Number(double value) => value.ToString("F1", CultureInfo.InvariantCulture);

    private static string Percentiles(IEnumerable<long> ticks)
    {
        long[] sorted = [.. ticks];
        Array.Sort(sorted);
        if (sorted.Length == 0)
        {
            return "no sample";
        }

        string At(double fraction) => (sorted[(int)Math.Ceiling(fraction * sorted.Length) - 1] * 1000.0 / Stopwatch.Frequency).ToString("F2", CultureInfo.InvariantCulture);
        return $"{At(0.50)} / {At(0.95)} / {At(0.99)} / {At(1.0)} ({sorted.Length} samples)";
    }

    // The three load averages and nothing else of the machine. Linux only, like the tests' other platform checks.
    private static string LoadAverage() =>
        File.Exists("/proc/loadavg") ? string.Join(' ', File.ReadAllText("/proc/loadavg").Split(' ').Take(3)) : "not available";

    public TestContext? TestContext { get; set; }

    // The connections reads hold open. Until Release, a read that has opened one stays there.
    private sealed class HeldConnections : DbConnectionInterceptor
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _now;
        private int _peak;

        public int Now => Volatile.Read(ref _now);

        public int Peak => Volatile.Read(ref _peak);

        public void Release() => _release.TrySetResult();

        public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            int now = Interlocked.Increment(ref _now);
            for (int peak = Peak; now > peak;)
            {
                peak = Interlocked.CompareExchange(ref _peak, now, peak);
            }

            return _release.Task.WaitAsync(cancellationToken);
        }

        public override Task ConnectionClosedAsync(DbConnection connection, ConnectionEndEventData eventData)
        {
            Interlocked.Decrement(ref _now);
            return Task.CompletedTask;
        }
    }
}
