using System.Buffers;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using EccentricWare.Web3.Auditing.Tests.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>The lifetime of a page of rows: its pooled buffer is cleared and returned once, and a disposed page shows nothing.</summary>
[TestClass]
public sealed class EfAuditReaderPageTests
{
    public TestContext TestContext { get; set; } = null!;

    private async Task<AuditRowPage> ReadAsync()
    {
        await using SqliteReadHost host = new();
        await host.SeedAsync([ReadEvents.Decision("tenant-a", "evt-canary-1"), ReadEvents.Decision("tenant-a", "evt-canary-2", at: 1, parent: "evt-canary-1")], TestContext.CancellationToken);
        return await host.Reader().ReadRowsByTimeAsync("tenant-a", ReadEvents.At(0), ReadEvents.At(10), cancellationToken: TestContext.CancellationToken);
    }

    // The size bounds in the command text count bytes in the database's encoding, and the limits are UTF-8 bytes. In a UTF-16 database
    // the longest values the writer stores take twice the limit and must still be read.
    [TestMethod]
    [Timeout(60_000)]
    public async Task InAUtf16Database_TheLongestStoredValuesAreStillRead()
    {
        await using SqliteReadHost host = new(sql => "PRAGMA encoding = 'UTF-16le';\n" + sql);
        Assert.AreEqual("UTF-16le", await host.ScalarAsync("PRAGMA encoding", TestContext.CancellationToken));
        // Sixty-four bytes each, broken up so that neither looks like a hash or a key.
        string eventId = string.Concat(Enumerable.Repeat("evt-", 16));
        string parent = string.Concat(Enumerable.Repeat("par-", 16));
        await host.SeedAsync([ReadEvents.Decision("tenant-a", eventId, parent: parent)], TestContext.CancellationToken);

        using AuditRowPage rows = await host.Reader().ReadRowAsync("tenant-a", eventId, TestContext.CancellationToken);
        AuditEventPage events = await host.Reader().ReadEventAsync("tenant-a", eventId, TestContext.CancellationToken);

        Assert.AreEqual((AuditReadStatus.Success, 1), (rows.Status, rows.Count));
        Assert.AreEqual((eventId, parent), (rows[0].GetEventId(), rows[0].GetParentEventId()));
        Assert.AreEqual(AuditReadStatus.Success, events.Status);
    }

    // Between the limit and twice the limit the command text lets a value through, so the decoder has to refuse it.
    [TestMethod]
    [Timeout(60_000)]
    public async Task AValueJustOverItsLimit_WhichTheCommandTextLetsThrough_IsCorrupt()
    {
        await using SqliteReadHost host = new();
        await host.SeedAsync([ReadEvents.Decision("tenant-a", "evt-1")], TestContext.CancellationToken);
        await host.TamperAsync("tenant-a", "evt-1", "producer", string.Concat(Enumerable.Repeat("prod-", 13)), TestContext.CancellationToken);

        using AuditRowPage rows = await host.Reader().ReadRowAsync("tenant-a", "evt-1", TestContext.CancellationToken);
        AuditEventPage events = await host.Reader().ReadEventAsync("tenant-a", "evt-1", TestContext.CancellationToken);

        PageAssert.Refused(AuditReadStatus.CorruptRecord, rows);
        Assert.AreEqual(AuditReadStatus.CorruptRecord, events.Status);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ADisposedPage_ShowsNoRow_ThroughTheIndexerOrAViewTakenBefore()
    {
        AuditRowPage page = await ReadAsync();
        AuditRow row = page[1];
        page.Dispose();

        Assert.Throws<ObjectDisposedException>(() => page[0]);
        foreach (Action use in new Action[]
        {
            () => _ = row.Scope,
            () => _ = row.EventIdUtf8.Length,
            () => _ = row.ProducerUtf8.Length,
            () => _ = row.OperationIdUtf8.Length,
            () => _ = row.AttemptIdUtf8.Length,
            () => _ = row.ParentEventIdUtf8.Length,
            () => _ = row.ItemOrdinal,
            () => _ = row.Kind,
            () => _ = row.ObservedAt,
            () => _ = row.Disposition,
            () => _ = row.ObservedOutcome,
            () => _ = row.ActionWithheld,
            () => _ = row.ContentFingerprint,
            () => _ = row.SchemaVersion,
            () => row.GetEventId(),
            () => row.GetProducer(),
            () => row.GetOperationId(),
            () => row.GetAttemptId(),
            () => row.GetParentEventId(),
        })
        {
            Assert.Throws<ObjectDisposedException>(use);
        }

        Assert.AreEqual((AuditReadStatus.Success, 2), (page.Status, page.Count), "the outcome stays readable");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AnIndexOutsideThePage_IsOutOfRange()
    {
        using AuditRowPage page = await ReadAsync();

        Assert.Throws<ArgumentOutOfRangeException>(() => page[-1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => page[2]);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Disposal_ClearsTheBuffer_SoTheNextReadCannotSeeTheRows()
    {
        AuditRowPage page = await ReadAsync();
        byte[] buffer = page.Buffer!;
        Assert.IsGreaterThanOrEqualTo(0, buffer.AsSpan().IndexOf("evt-canary-1"u8), "the rows are in the buffer");

        page.Dispose();

        Assert.IsNull(page.Buffer);
        Assert.IsFalse(buffer.AsSpan().ContainsAnyExcept((byte)0), "cleared before it went back to the pool");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ABufferOutgrownWhileThePageFills_IsClearedBeforeItGoesBack()
    {
        SyntheticReader reader = new(
            "tenant-a", new string('e', 64), new string('p', 64), new string('o', 64), 0L, new string('t', 64), "decision", 0L, new string('q', 64),
            "deny", null, true, "0123456789abcdef", 1L);
        using AuditRowPage page = new(new AuditReadFilter("tenant-a"), 16, postgres: true);
        byte[] first = page.Buffer!;

        for (int i = 0; i < 16; i++)
        {
            Assert.AreEqual(AuditReadStatus.Success, page.Add(reader));
        }

        Assert.AreNotSame(first, page.Buffer, "the rows outgrew the first buffer");
        Assert.IsFalse(first.AsSpan().ContainsAnyExcept((byte)0));
        Assert.AreEqual(new string('e', 64), page[0].GetEventId());
        Assert.AreEqual(new string('q', 64), page[15].GetParentEventId());
    }

    // ---- the buffers a read rents and never hands to the host ----

    // The shared pool gives a thread the array it returned last, so the next rent of a size on this thread takes the one primed here.
    // A SQLite read runs on its caller's thread, so what it rented and gave back can then be looked at.
    private static byte[] Primed(int size)
    {
        byte[] array = ArrayPool<byte>.Shared.Rent(size);
        array.AsSpan().Fill((byte)'X');
        ArrayPool<byte>.Shared.Return(array);
        return array;
    }

    private static void AssertGivenBackCleared(byte[] primed)
    {
        byte[] next = ArrayPool<byte>.Shared.Rent(primed.Length);
        try
        {
            Assert.AreSame(primed, next, "the read gave back the array it rented");
            Assert.IsFalse(next.AsSpan().ContainsAnyExcept((byte)0), "cleared before it went back to the pool");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(next, clearArray: true);
        }
    }

    private static T OnThisThread<T>(ValueTask<T> read)
    {
        Assert.IsTrue(read.IsCompleted, "a SQLite read runs on its caller's thread");
        return read.ResultBlocking();
    }

    // A page size whose buffer is larger than anything else on the path rents.
    private const int LargePage = 500;

    private static int RowBufferSize()
    {
        using AuditRowPage probe = new(new AuditReadFilter("tenant-a"), LargePage, postgres: false);
        return probe.Buffer!.Length;
    }

    private async Task<SqliteReadHost> TwoEventsAsync()
    {
        SqliteReadHost host = new();
        await host.SeedAsync([ReadEvents.Decision("tenant-a", "evt-canary-1", at: 0), ReadEvents.Decision("tenant-a", "evt-canary-2", at: 1)], TestContext.CancellationToken);
        return host;
    }

    private static ValueTask<AuditRowPage> RowsAsync(EfAuditReader<AuditTestContext> reader) =>
        reader.ReadRowsByTimeAsync("tenant-a", ReadEvents.At(0), ReadEvents.At(10), LargePage);

    // The first row is in the buffer when the second is refused, and the host never gets the page, so the read has to dispose it.
    [TestMethod]
    [Timeout(60_000)]
    public async Task ARefusedPagesBuffer_IsClearedAndGivenBack()
    {
        await using SqliteReadHost host = await TwoEventsAsync();
        await host.TamperAsync("tenant-a", "evt-canary-2", "kind", "no-such-kind", TestContext.CancellationToken);
        EfAuditReader<AuditTestContext> reader = host.Reader();
        using (AuditRowPage warmUp = OnThisThread(RowsAsync(reader)))
        {
            Assert.AreEqual(AuditReadStatus.CorruptRecord, warmUp.Status);
        }

        byte[] primed = Primed(RowBufferSize());
        using AuditRowPage page = OnThisThread(RowsAsync(reader));

        Assert.AreEqual(AuditReadStatus.CorruptRecord, page.Status);
        AssertGivenBackCleared(primed);
    }

    // The stored record, which holds every identifier and reference, is copied to a pooled buffer to be parsed.
    [TestMethod]
    [Timeout(60_000)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TheBufferARecordWasParsedFrom_IsClearedAndGivenBack(bool refused)
    {
        await using SqliteReadHost host = await TwoEventsAsync();
        if (refused)
        {
            await host.TamperAsync("tenant-a", "evt-canary-2", "record", "{}", TestContext.CancellationToken);
        }

        EfAuditReader<AuditTestContext> reader = host.Reader();
        ValueTask<AuditEventPage> Events() => reader.ReadEventsByTimeAsync("tenant-a", ReadEvents.At(0), ReadEvents.At(10));
        AuditReadStatus expected = refused ? AuditReadStatus.CorruptRecord : AuditReadStatus.Success;
        Assert.AreEqual(expected, OnThisThread(Events()).Status);
        byte[] primed = Primed(AuditCanonicalParser.MaxRecordBytes + 1);

        AuditEventPage page = OnThisThread(Events());

        Assert.AreEqual(expected, page.Status);
        AssertGivenBackCleared(primed);
    }

    // The page is filled when the command is disposed, and a failure there fails the read: the page is then nobody's but the read's.
    [TestMethod]
    [Timeout(60_000)]
    public async Task WhenDisposingTheCommandFails_TheFilledPagesBuffer_IsStillClearedAndGivenBack()
    {
        await using SqliteReadHost host = await TwoEventsAsync();
        using SqliteConnection connection = new CommandDisposalFails(host.ConnectionString);
        EfAuditReader<AuditTestContext> reader = ReadHost.Reader(new TestContextFactory(b => b.UseSqlite(connection)));
        using (AuditRowPage warmUp = OnThisThread(RowsAsync(reader)))
        {
            Assert.AreEqual(AuditReadStatus.StorageUnavailable, warmUp.Status, "the disposal failed, and with it the read");
        }

        byte[] primed = Primed(RowBufferSize());
        using AuditRowPage page = OnThisThread(RowsAsync(reader));

        Assert.AreEqual(AuditReadStatus.StorageUnavailable, page.Status);
        AssertGivenBackCleared(primed);
    }

    // What the reads page says of the count where it and the rows, or the status, could be taken to differ.
    [TestMethod]
    [Timeout(60_000)]
    public async Task IntegrityViolations_CountsOnlyARowAPageWouldReturn_AndCountsItThoughTheDisposalThenFails()
    {
        await using SqliteReadHost host = new(script => script.Replace("\"scope\" TEXT NOT NULL", "\"scope\" TEXT NOT NULL COLLATE NOCASE", StringComparison.Ordinal));
        await host.SeedAsync([ReadEvents.Decision("acme", "evt-1", at: 1), ReadEvents.Decision("ACME", "evt-2", at: 2)], TestContext.CancellationToken);
        EfAuditReader<AuditTestContext> reader = host.Reader();
        DateTimeOffset from = ReadEvents.At(0);
        DateTimeOffset to = ReadEvents.At(100);

        // The other spelling's row is the one read past the page: it is not checked until the page that would return it.
        AuditEventPage events = await reader.ReadEventsByTimeAsync("acme", from, to, 1, cancellationToken: TestContext.CancellationToken);
        Assert.AreEqual((AuditReadStatus.Success, true), (events.Status, events.HasMore));
        using (AuditRowPage first = await reader.ReadRowsByTimeAsync("acme", from, to, 1, cancellationToken: TestContext.CancellationToken))
        {
            Assert.AreEqual((AuditReadStatus.Success, true, 0L), (first.Status, first.HasMore, reader.IntegrityViolations));
            using AuditRowPage second = await reader.ReadRowsByTimeAsync("acme", from, to, 1, first.NextCursor, TestContext.CancellationToken);
            Assert.AreEqual((AuditReadStatus.IntegrityViolation, 1L), (second.Status, reader.IntegrityViolations));
        }

        CapturingLogger log = new();
        using SqliteConnection connection = new CommandDisposalFails(host.ConnectionString);
        EfAuditReader<AuditTestContext> failing = ReadHost.Reader(new TestContextFactory(b => b.UseSqlite(connection)), new EfAuditReaderOptions { Logger = log });
        using AuditRowPage refused = await failing.ReadRowAsync("Acme", "evt-1", TestContext.CancellationToken);

        Assert.AreEqual((AuditReadStatus.StorageUnavailable, 1L), (refused.Status, failing.IntegrityViolations));
        Assert.AreEqual(3000, Assert.ContainsSingle(log.Entries).Id.Id);
    }

    // SQLite runs a statement to its next row without looking at the token, and the reader looks again before each row.
    [TestMethod]
    [Timeout(60_000)]
    [DataRow(false, AuditReadStatus.Cancelled)]
    [DataRow(true, AuditReadStatus.Timeout)]
    public async Task OnSqlite_ACancellationOrTimeoutAfterTheStatementStarted_IsSeenBeforeARowIsTaken(bool timesOut, AuditReadStatus expected)
    {
        await using SqliteReadHost host = await TwoEventsAsync();
        using CancellationTokenSource caller = new();
        using SqliteConnection connection = new AfterTheStatementStarted(
            // The timeout row waits for the read's own token, so it does not depend on how soon a busy machine fires the timer.
            host.ConnectionString, timesOut ? token => token.WaitHandle.WaitOne(TimeSpan.FromSeconds(30)) : _ => caller.Cancel());
        EfAuditReader<AuditTestContext> reader = ReadHost.Reader(
            new TestContextFactory(b => b.UseSqlite(connection)), new EfAuditReaderOptions { ReadTimeout = TimeSpan.FromSeconds(timesOut ? 1 : 30) });

        using AuditRowPage page = await reader.ReadRowsByTimeAsync("tenant-a", ReadEvents.At(0), ReadEvents.At(10), cancellationToken: caller.Token);

        Assert.AreEqual(expected, page.Status);
    }

    // A connection that runs something once a statement over the audit table has reached its first row.
    private sealed class AfterTheStatementStarted(string connectionString, Action<CancellationToken> then) : SqliteConnection(connectionString)
    {
        protected override DbCommand CreateDbCommand() => new Command(then) { Connection = this };

        private sealed class Command(Action<CancellationToken> then) : SqliteCommand
        {
            protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
            {
                DbDataReader reader = await base.ExecuteDbDataReaderAsync(behavior, cancellationToken);
                if (CommandText.Contains("web3_audit_events", StringComparison.Ordinal))
                {
                    then(cancellationToken);
                }

                return reader;
            }
        }
    }

    // A connection whose commands over the audit table fail as they are disposed.
    private sealed class CommandDisposalFails(string connectionString) : SqliteConnection(connectionString)
    {
        protected override DbCommand CreateDbCommand() => new Command { Connection = this };

        private sealed class Command : SqliteCommand
        {
            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
                if (disposing && CommandText.Contains("web3_audit_events", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("injected: the command's disposal failed");
                }
            }
        }
    }

    // A database does not return a row outside the range it was asked for unless something is wrong with it, so the check is put to
    // the decoder directly.
    [TestMethod]
    [Timeout(60_000)]
    [DataRow(2L, 100L, AuditReadStatus.Success)]
    [DataRow(4L, 199L, AuditReadStatus.Success)]
    [DataRow(1L, 100L, AuditReadStatus.IntegrityViolation)]
    [DataRow(5L, 100L, AuditReadStatus.IntegrityViolation)]
    [DataRow(2L, 99L, AuditReadStatus.IntegrityViolation)]
    [DataRow(2L, 200L, AuditReadStatus.IntegrityViolation)]
    public void ARowOutsideTheAskedRange_IsRefused_HoweverItCameBack(long item, long observedAt, AuditReadStatus expected)
    {
        SyntheticReader reader = new("tenant-a", "evt-1", "producer", "op-1", item, "attempt-1", "decision", observedAt, null, "deny", null, true, "0123456789abcdef", 1L);
        using AuditRowPage page = new(
            new AuditReadFilter("tenant-a") { MinItemOrdinal = 2, MaxItemOrdinal = 4, FirstMillisecond = 100, LastMillisecond = 199 }, 1, postgres: true);

        Assert.AreEqual(expected, page.Add(reader));
        Assert.AreEqual(expected == AuditReadStatus.Success ? 1 : 0, page.Count);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ASecondDisposal_ReturnsNothingTwice_SoNoTwoRentersShareTheBuffer()
    {
        AuditRowPage page = await ReadAsync();
        int length = page.Buffer!.Length;

        page.Dispose();
        page.Dispose();

        byte[] first = ArrayPool<byte>.Shared.Rent(length);
        byte[] second = ArrayPool<byte>.Shared.Rent(length);
        Assert.AreNotSame(first, second);
        ArrayPool<byte>.Shared.Return(first);
        ArrayPool<byte>.Shared.Return(second);
    }

    // The threads dispose one page at the same moment, then each rents before any returns, on its own thread, because the pool keeps a
    // returned array for the thread that returned it. A buffer returned twice is then held by two of them.
    // What this catches: a disposal that reads the buffer, is delayed, and only then forgets it, whose second caller returns it again.
    // What it may miss: the same two steps with nothing between them. That window is a few instructions wide, so a pass is not proof
    // that the disposal is atomic; the exchange in Dispose is what makes it so.
    // The rounds are also bounded by time, so on contended processors the test ends with fewer of them.
    [TestMethod]
    [Timeout(60_000)]
    public void DisposalsFromManyThreadsAtOnce_NeverGiveOneBufferToTwoRenters()
    {
        const int Threads = 4;
        const int Rounds = 5_000;
        const int Capacity = 16;
        AuditReadFilter filter = new("tenant-a");
        int length;
        using (AuditRowPage probe = new(filter, Capacity, postgres: true))
        {
            length = probe.Buffer!.Length;
        }

        AuditRowPage page = null!;
        byte[][] bytes = new byte[Threads][];
        AuditRowPage.Row[][] rows = new AuditRowPage.Row[Threads][];
        bool shared = false;
        bool stop = false; // decided by this thread alone, before the last signal of a round, so the barrier counts stay matched
        using Barrier barrier = new(Threads + 1);
        Thread[] disposers = Enumerable.Range(0, Threads).Select(n => new Thread(() =>
        {
            while (!stop)
            {
                barrier.SignalAndWait(); // the page is ready
                page.Dispose();
                barrier.SignalAndWait(); // every disposal has ended
                bytes[n] = ArrayPool<byte>.Shared.Rent(length);
                rows[n] = ArrayPool<AuditRowPage.Row>.Shared.Rent(Capacity);
                barrier.SignalAndWait(); // every thread holds its arrays
                barrier.SignalAndWait(); // they were compared

                // An array that two threads hold is not returned: it would stay in the pool twice for the tests that follow.
                if (!shared)
                {
                    ArrayPool<byte>.Shared.Return(bytes[n]);
                    ArrayPool<AuditRowPage.Row>.Shared.Return(rows[n]);
                }
            }
        }) { IsBackground = true }).ToArray();
        Array.ForEach(disposers, thread => thread.Start());

        int buffers = Threads;
        int rowArrays = Threads;
        Stopwatch clock = Stopwatch.StartNew();
        for (int round = 0; !stop; round++)
        {
            page = new(filter, Capacity, postgres: true);
            barrier.SignalAndWait();
            barrier.SignalAndWait();
            barrier.SignalAndWait();
            buffers = bytes.Distinct().Count();
            rowArrays = rows.Distinct().Count();
            shared = buffers != Threads || rowArrays != Threads;
            stop = shared || round + 1 >= Rounds || clock.Elapsed > TimeSpan.FromSeconds(5);
            barrier.SignalAndWait();
        }

        Array.ForEach(disposers, thread => thread.Join());
        Assert.AreEqual((Threads, Threads), (buffers, rowArrays), "distinct buffers and row arrays among the threads that rented");
    }

    // Rent and construction are on one thread with nothing between them, so the pool hands the page the array just returned to it.
    // The test asserts that it did: without that it would prove nothing.
    [TestMethod]
    [Timeout(60_000)]
    public void ABufferLeftDirtyByAnotherUser_NeverShowsInAPage()
    {
        SyntheticReader reader = new(
            "tenant-a", "evt-1", "producer", "op-1", 0L, "attempt-1", "decision", 0L, "evt-0", "deny", null, true, "0123456789abcdef", 1L);
        AuditReadFilter filter = new("tenant-a");
        int size;
        using (AuditRowPage probe = new(filter, 4, postgres: true))
        {
            size = probe.Buffer!.Length;
        }

        byte[] dirty = ArrayPool<byte>.Shared.Rent(size);
        dirty.AsSpan().Fill((byte)'X');
        ArrayPool<byte>.Shared.Return(dirty);

        using AuditRowPage page = new(filter, 4, postgres: true);
        Assert.AreSame(dirty, page.Buffer, "the page rents the dirtied array");
        Assert.AreEqual(AuditReadStatus.Success, page.Add(reader));
        Assert.AreEqual(AuditReadStatus.Success, page.Add(reader));

        for (int i = 0; i < 2; i++)
        {
            AuditRow row = page[i];
            CollectionAssert.AreEqual(
                new[] { "evt-1", "producer", "op-1", "attempt-1", "evt-0" },
                new[]
                {
                    Encoding.UTF8.GetString(row.EventIdUtf8), Encoding.UTF8.GetString(row.ProducerUtf8), Encoding.UTF8.GetString(row.OperationIdUtf8),
                    Encoding.UTF8.GetString(row.AttemptIdUtf8), Encoding.UTF8.GetString(row.ParentEventIdUtf8),
                });
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ADefaultRow_IsARowOfNoPage_AndEveryMemberSaysSo()
    {
        AuditRow row = default;

        foreach (System.Reflection.PropertyInfo property in typeof(AuditRow).GetProperties().Where(p => !p.PropertyType.IsByRefLike))
        {
            System.Reflection.TargetInvocationException thrown = Assert.Throws<System.Reflection.TargetInvocationException>(() => property.GetValue(row), property.Name);
            Assert.IsInstanceOfType<InvalidOperationException>(thrown.InnerException, property.Name);
        }

        foreach (Action use in new Action[]
        {
            () => _ = row.EventIdUtf8.Length,
            () => _ = row.ProducerUtf8.Length,
            () => _ = row.OperationIdUtf8.Length,
            () => _ = row.AttemptIdUtf8.Length,
            () => _ = row.ParentEventIdUtf8.Length,
            () => row.GetEventId(),
            () => row.GetProducer(),
            () => row.GetOperationId(),
            () => row.GetAttemptId(),
            () => row.GetParentEventId(),
        })
        {
            Assert.Throws<InvalidOperationException>(use);
        }
    }
}
