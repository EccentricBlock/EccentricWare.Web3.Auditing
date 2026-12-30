using System.Globalization;
using System.Text;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// The read contract, run once against SQLite files and once against PostgreSQL, both with the table of the checked-in script:
/// what each query returns, the order and the cursor walk, and what a damaged row gives.
/// </summary>
public abstract class EfAuditReaderContractTests
{
    private const int Limit = PostgresFixture.TestTimeout;

    private protected abstract Task<ReadHost> NewHostAsync();

    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Token => TestContext.CancellationToken;

    private static DateTimeOffset From => ReadEvents.At(0);

    private static DateTimeOffset To => ReadEvents.At(1_000_000);

    private static List<Web3AuditEvent> Kinds(string scope)
    {
        Web3AuditEvent decision = (EventSpec.Decision() with
        {
            Scope = scope, EventId = "evt-decision", ParentEventId = "evt-parent", ActionWithheld = true, Disposition = AuditDisposition.Review,
            Comparison = AuditComparison.Mismatch, FindingCodes = ["AMOUNT_MISMATCH", "TX-01"], GapCodes = ["PRIOR_ALLOWANCE_MISSING"],
            EvidenceReferences = ["evidence:capture-17"],
        }).Build();
        Web3AuditEvent verification = new(
            Web3AuditEventKind.Verification, scope, "verifier", "evt-verification", "op-1", 1, "attempt-2", ReadEvents.At(5), disposition: AuditDisposition.NotRun);
        Web3AuditEvent outcome = new(
            Web3AuditEventKind.Outcome, scope, "dispatcher", "evt-outcome", "op-1", 2, "attempt-3", ReadEvents.At(10),
            parentEventId: "evt-decision", observedOutcome: AuditObservedOutcome.NotDispatched);
        return [decision, verification, outcome];
    }

    private static void AssertRow(Web3AuditEvent expected, AuditRow row)
    {
        Assert.AreEqual(expected.Scope, row.Scope);
        Assert.AreEqual(expected.EventId, row.GetEventId());
        Assert.AreEqual(expected.EventId, Encoding.UTF8.GetString(row.EventIdUtf8));
        Assert.AreEqual(expected.Producer, row.GetProducer());
        Assert.AreEqual(expected.Producer, Encoding.UTF8.GetString(row.ProducerUtf8));
        Assert.AreEqual(expected.OperationId, row.GetOperationId());
        Assert.AreEqual(expected.OperationId, Encoding.UTF8.GetString(row.OperationIdUtf8));
        Assert.AreEqual(expected.AttemptId, row.GetAttemptId());
        Assert.AreEqual(expected.AttemptId, Encoding.UTF8.GetString(row.AttemptIdUtf8));
        Assert.AreEqual(expected.ParentEventId, row.GetParentEventId());
        Assert.AreEqual(expected.ParentEventId ?? string.Empty, Encoding.UTF8.GetString(row.ParentEventIdUtf8));
        Assert.AreEqual(expected.ItemOrdinal, row.ItemOrdinal);
        Assert.AreEqual(expected.Kind, row.Kind);
        Assert.AreEqual(expected.ObservedAt, row.ObservedAt);
        Assert.AreEqual(expected.Disposition, row.Disposition);
        Assert.AreEqual(expected.ObservedOutcome, row.ObservedOutcome);
        Assert.AreEqual(expected.ActionWithheld, row.ActionWithheld);
        Assert.AreEqual(expected.ContentFingerprint, row.ContentFingerprint);
        Assert.AreEqual(expected.SchemaVersion, row.SchemaVersion);
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task APointLookup_ReturnsTheStoredEvent_AsARowAndValidated_AndNothingForAnotherKeyOrScope()
    {
        await using ReadHost host = await NewHostAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader();
        List<Web3AuditEvent> events = Kinds(host.Scope);
        await host.SeedAsync(events, Token);

        foreach (Web3AuditEvent expected in events)
        {
            using AuditRowPage rows = await reader.ReadRowAsync(host.Scope, expected.EventId, Token);
            Assert.AreEqual(AuditReadStatus.Success, rows.Status);
            Assert.AreEqual(1, rows.Count);
            Assert.IsFalse(rows.HasMore);
            AssertRow(expected, rows[0]);

            AuditEventPage validated = await reader.ReadEventAsync(host.Scope, expected.EventId, Token);
            Assert.AreEqual(AuditReadStatus.Success, validated.Status);
            Assert.AreEqual(expected, Assert.ContainsSingle(validated.Events));
            Assert.IsFalse(validated.HasMore);
        }

        foreach ((string scope, string id) in new[] { (host.Scope, "evt-none"), (host.Scope + "2", "evt-decision") })
        {
            using AuditRowPage rows = await reader.ReadRowAsync(scope, id, Token);
            Assert.AreEqual(AuditReadStatus.Success, rows.Status);
            Assert.AreEqual(0, rows.Count);
            AuditEventPage validated = await reader.ReadEventAsync(scope, id, Token);
            Assert.AreEqual(AuditReadStatus.Success, validated.Status);
            Assert.IsEmpty(validated.Events);
        }

        Assert.AreEqual(0, reader.InFlightReads, "every read gives its admission back");
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task ByOperation_ReturnsThatOperationInItemThenIdOrder_WithinTheOrdinalRange_PageByPage()
    {
        await using ReadHost host = await NewHostAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader();

        // Ordinals tie in threes, and the IDs are inserted against their order.
        List<Web3AuditEvent> events = [.. Enumerable.Range(0, 20).Reverse().Select(i => ReadEvents.Decision(host.Scope, ReadEvents.Id(i), at: 100 - i, item: i / 3))];
        events.Add(ReadEvents.Decision(host.Scope, "other-operation", operationId: "op-2", item: 1));
        events.Add(ReadEvents.Decision(host.Scope + "2", ReadEvents.Id(0), item: 1));
        await host.SeedAsync(events, Token);
        List<Web3AuditEvent> all = [.. events.Take(20).OrderBy(e => e.ItemOrdinal).ThenBy(e => e.EventId, StringComparer.Ordinal)];

        foreach (int size in new[] { 1, 3, 7, 20, 21 })
        {
            List<string> ids = await Walk.RowsAsync(cursor => reader.ReadRowsByOperationAsync(host.Scope, "op-1", pageSize: size, cursor: cursor, cancellationToken: Token), size);
            CollectionAssert.AreEqual(all.Select(e => e.EventId).ToArray(), ids, $"pages of {size}");

            List<Web3AuditEvent> validated = await Walk.EventsAsync(cursor => reader.ReadEventsByOperationAsync(host.Scope, "op-1", pageSize: size, cursor: cursor, cancellationToken: Token), size);
            CollectionAssert.AreEqual(all, validated, $"pages of {size}");
        }

        // Both ends of the ordinal range are included.
        foreach ((int min, int max) in new[] { (0, 0), (2, 4), (6, 6), (7, int.MaxValue), (3, 3) })
        {
            string[] expected = [.. all.Where(e => e.ItemOrdinal >= min && e.ItemOrdinal <= max).Select(e => e.EventId)];
            List<string> ids = await Walk.RowsAsync(cursor => reader.ReadRowsByOperationAsync(host.Scope, "op-1", 2, cursor, min, max, Token), 2);
            CollectionAssert.AreEqual(expected, ids, $"ordinals {min} to {max}");
        }

        // A third argument is the page size, as in the time reads, not the first ordinal.
        using AuditRowPage two = await reader.ReadRowsByOperationAsync(host.Scope, "op-1", 2, cancellationToken: Token);
        CollectionAssert.AreEqual(new[] { all[0].EventId, all[1].EventId }, new[] { two[0].GetEventId(), two[1].GetEventId() });
        AuditEventPage twoEvents = await reader.ReadEventsByOperationAsync(host.Scope, "op-1", 2, cancellationToken: Token);
        CollectionAssert.AreEqual(all.Take(2).ToArray(), twoEvents.Events.ToArray());

        using AuditRowPage page = await reader.ReadRowsByOperationAsync(host.Scope, "op-1", pageSize: 20, cancellationToken: Token);
        AssertRow(all[0], page[0]);
        AssertRow(all[19], page[19]);
        Assert.IsFalse(page.HasMore, "a page that holds exactly the last row has no next page");
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task ACursorFromAPositionBeforeTheOrdinalRange_StartsAtTheRange()
    {
        await using ReadHost host = await NewHostAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader();
        await host.SeedAsync(Enumerable.Range(0, 10).Select(i => ReadEvents.Decision(host.Scope, ReadEvents.Id(i), item: i)), Token);
        using AuditRowPage first = await reader.ReadRowsByOperationAsync(host.Scope, "op-1", pageSize: 2, cancellationToken: Token);

        using AuditRowPage rows = await reader.ReadRowsByOperationAsync(host.Scope, "op-1", 10, first.NextCursor, 5, 7, Token);

        Assert.AreEqual(AuditReadStatus.Success, rows.Status);
        CollectionAssert.AreEqual(new[] { 5, 6, 7 }, Enumerable.Range(0, rows.Count).Select(i => rows[i].ItemOrdinal).ToArray());
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task ByTime_IncludesTheStartAndExcludesTheEnd_AndOrdersByTimeThenId()
    {
        await using ReadHost host = await NewHostAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader();
        await host.SeedAsync(
            [
                ReadEvents.Decision(host.Scope, "d", at: 10), ReadEvents.Decision(host.Scope, "c", at: 11), ReadEvents.Decision(host.Scope, "b", at: 11),
                ReadEvents.Decision(host.Scope, "a", at: 12), ReadEvents.Decision(host.Scope + "2", "x", at: 11),
            ],
            Token);

        async Task<List<string>> Ids(DateTimeOffset from, DateTimeOffset to) =>
            await Walk.RowsAsync(cursor => reader.ReadRowsByTimeAsync(host.Scope, from, to, 1, cursor, Token), 1);

        CollectionAssert.AreEqual(new[] { "d", "b", "c", "a" }, await Ids(From, To));
        CollectionAssert.AreEqual(new[] { "d", "b", "c" }, await Ids(ReadEvents.At(10), ReadEvents.At(12)));
        CollectionAssert.AreEqual(new[] { "b", "c" }, await Ids(ReadEvents.At(11), ReadEvents.At(12)));

        // Stored times are whole milliseconds. A bound between two of them keeps the meaning "from, included; to, excluded".
        TimeSpan tick = TimeSpan.FromTicks(1);
        CollectionAssert.AreEqual(new[] { "b", "c", "a" }, await Ids(ReadEvents.At(10) + tick, To));
        CollectionAssert.AreEqual(new[] { "b", "c" }, await Ids(ReadEvents.At(11) - tick, ReadEvents.At(11) + tick));
        CollectionAssert.AreEqual(new[] { "d" }, await Ids(ReadEvents.At(10) - tick, ReadEvents.At(11) - tick));
        Assert.IsEmpty(await Ids(ReadEvents.At(11) + tick, ReadEvents.At(12)));

        // The same instants written with another offset select the same rows.
        CollectionAssert.AreEqual(new[] { "b", "c" }, await Ids(ReadEvents.At(11).ToOffset(TimeSpan.FromHours(5)), ReadEvents.At(12).ToOffset(TimeSpan.FromHours(-7))));
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task MoreTiedTimesThanAPage_AreNeitherSkippedNorRepeated_OnBothResultKinds()
    {
        await using ReadHost host = await NewHostAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader();
        List<Web3AuditEvent> events =
        [
            .. Enumerable.Range(0, 25).Select(i => ReadEvents.Decision(host.Scope, ReadEvents.Id(i), at: 7)),
            .. Enumerable.Range(25, 5).Select(i => ReadEvents.Decision(host.Scope, ReadEvents.Id(i), at: 8)),
        ];
        await host.SeedAsync(events, Token);

        List<string> ids = await Walk.RowsAsync(cursor => reader.ReadRowsByTimeAsync(host.Scope, From, To, 4, cursor, Token), 4);
        CollectionAssert.AreEqual(events.Select(e => e.EventId).ToArray(), ids);
        List<Web3AuditEvent> validated = await Walk.EventsAsync(cursor => reader.ReadEventsByTimeAsync(host.Scope, From, To, 4, cursor, Token), 4);
        CollectionAssert.AreEqual(events, validated);
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task ARowCommittedDuringAWalk_WithAPositionAlreadyPassed_IsLeftToTheNextWalk()
    {
        await using ReadHost host = await NewHostAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader();
        await host.SeedAsync(Enumerable.Range(1, 6).Select(i => ReadEvents.Decision(host.Scope, ReadEvents.Id(i), at: i * 10)), Token);

        // A second connection inserts an earlier row and does not commit until the walk has passed its position.
        await using System.Data.Common.DbConnection other = await host.OpenAsync(Token);
        await using System.Data.Common.DbTransaction transaction = await other.BeginTransactionAsync(Token);
        await using (System.Data.Common.DbCommand insert = other.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = $"INSERT INTO web3_audit_events SELECT scope, 'late', producer, operation_id, item_ordinal, attempt_id, kind, observed_at_ms - 5, parent_event_id, disposition, outcome, action_withheld, content_fingerprint, schema_version, record FROM web3_audit_events WHERE scope = '{host.Scope}' AND event_id = '{ReadEvents.Id(1)}'";
            Assert.AreEqual(1, await insert.ExecuteNonQueryAsync(Token));
        }

        List<string> walked = [];
        string? cursor = null;
        using (AuditRowPage first = await reader.ReadRowsByTimeAsync(host.Scope, From, To, 2, cancellationToken: Token))
        {
            walked.AddRange([first[0].GetEventId(), first[1].GetEventId()]);
            cursor = first.NextCursor;
        }

        await transaction.CommitAsync(Token);
        walked.AddRange(await Walk.RowsAsync(next => reader.ReadRowsByTimeAsync(host.Scope, From, To, 2, next ?? cursor, Token), 2));

        CollectionAssert.AreEqual(Enumerable.Range(1, 6).Select(ReadEvents.Id).ToArray(), walked, "committed behind the cursor: not in this walk");
        List<string> again = await Walk.RowsAsync(next => reader.ReadRowsByTimeAsync(host.Scope, From, To, 2, next, Token), 2);
        CollectionAssert.AreEqual(new[] { "late" }.Concat(Enumerable.Range(1, 6).Select(ReadEvents.Id)).ToArray(), again);
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task WalksUnderConcurrentWrites_ReturnEveryEarlierRowOnce_AndNoRowTwice()
    {
        await using ReadHost host = await NewHostAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader();
        List<Web3AuditEvent> before = [.. Enumerable.Range(0, 60).Select(i => ReadEvents.Decision(host.Scope, ReadEvents.Id(i), at: i % 7, item: i % 5))];
        await host.SeedAsync(before, Token);
        // The SQLite host's script leaves a delete journal, on which the writer commits only with synchronous EXTRA.
        TestContextFactory factory = host.NewFactory(host.IsPostgres ? null : b => b.AddInterceptors(new PragmaInterceptor("synchronous=EXTRA")));
        EfAuditWriter<AuditTestContext> writer = new(factory, new EfAuditWriterOptions { AssertDurableCommit = true });

        // Each page of each walk is followed by a write whose position may be on either side of the cursor.
        int written = 100;
        async ValueTask Write()
        {
            int number = written++;
            AuditReceipt receipt = await writer.WriteAsync(ReadEvents.Decision(host.Scope, ReadEvents.Id(number), at: number % 11, item: number % 6), Token);
            Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
        }

        Task<AuditReceipt[]> writing = Task.Run(
            async () =>
            {
                AuditReceipt[] receipts = new AuditReceipt[20];
                for (int i = 0; i < receipts.Length; i++)
                {
                    receipts[i] = await writer.WriteAsync(ReadEvents.Decision(host.Scope, ReadEvents.Id(1000 + i), at: i % 9, item: i % 4), Token);
                }

                return receipts;
            },
            Token);
        foreach (Func<string?, ValueTask<AuditRowPage>> query in new Func<string?, ValueTask<AuditRowPage>>[]
        {
            cursor => reader.ReadRowsByTimeAsync(host.Scope, From, To, 5, cursor, Token),
            cursor => reader.ReadRowsByOperationAsync(host.Scope, "op-1", pageSize: 5, cursor: cursor, cancellationToken: Token),
        })
        {
            List<string> ids = await Walk.RowsAsync(
                async cursor =>
                {
                    AuditRowPage page = await query(cursor);
                    await Write();
                    return page;
                },
                5);

            Assert.HasCount(ids.Distinct(StringComparer.Ordinal).Count(), ids, "no row twice");
            CollectionAssert.IsSubsetOf(before.Select(e => e.EventId).ToArray(), ids, "every row committed before the walk began");
        }

        CollectionAssert.AreEqual(
            Enumerable.Repeat((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), 20).ToArray(),
            (await writing).Select(r => (r.Status, r.Reason)).ToArray(),
            "the reads cost the writer beside them nothing");
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task RandomRowsAndPageSizes_AreWalkedAsAnInMemoryModelOrdersThem()
    {
        await using ReadHost host = await NewHostAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader();
        const int Seed = 20261226;
        Random random = new(Seed);
        string[] prefixes = ["a", "B", "a-", "a.", "a_", "a:", "1", "10", "9", "Z", "z"];
        List<Web3AuditEvent> events =
        [
            .. Enumerable.Range(0, 250).Select(i => ReadEvents.Decision(
                host.Scope,
                prefixes[random.Next(prefixes.Length)] + "x" + i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                at: random.Next(12),
                operationId: "op-" + random.Next(3),
                item: random.Next(5))),
        ];
        await host.SeedAsync(events, Token);

        for (int round = 0; round < 12; round++)
        {
            int size = random.Next(1, 40);
            string operation = "op-" + random.Next(3);
            int min = random.Next(3);
            int max = min + random.Next(3);
            string[] byOperation =
            [
                .. events.Where(e => e.OperationId == operation && e.ItemOrdinal >= min && e.ItemOrdinal <= max)
                    .OrderBy(e => e.ItemOrdinal).ThenBy(e => e.EventId, StringComparer.Ordinal).Select(e => e.EventId),
            ];
            List<string> ids = await Walk.RowsAsync(cursor => reader.ReadRowsByOperationAsync(host.Scope, operation, size, cursor, min, max, Token), size);
            CollectionAssert.AreEqual(byOperation, ids, $"seed {Seed}, round {round}: {operation} {min}-{max} by {size}");

            int from = random.Next(12);
            int to = from + 1 + random.Next(6);
            string[] byTime =
            [
                .. events.Where(e => e.ObservedAt >= ReadEvents.At(from) && e.ObservedAt < ReadEvents.At(to))
                    .OrderBy(e => e.ObservedAt).ThenBy(e => e.EventId, StringComparer.Ordinal).Select(e => e.EventId),
            ];
            ids = await Walk.RowsAsync(cursor => reader.ReadRowsByTimeAsync(host.Scope, ReadEvents.At(from), ReadEvents.At(to), size, cursor, Token), size);
            CollectionAssert.AreEqual(byTime, ids, $"seed {Seed}, round {round}: time {from}-{to} by {size}");
        }
    }

    // A connection that drops under a read, and a command that fails, while other reads and the writer go on. Each fault is seen
    // by the call it hit and by no other.
    [TestMethod]
    [Timeout(Limit)]
    public async Task ReadsAndWritesGoOn_WhileAConnectionDropsAndACommandFails()
    {
        await using ReadHost host = await NewHostAsync();
        if (!host.IsPostgres)
        {
            // So that SQLite's readers do not wait on the writer. Every timeout below is far above any wait.
            await host.ExecuteAsync("PRAGMA journal_mode=WAL", Token);
        }

        TimeSpan patient = TimeSpan.FromSeconds(60);
        List<Web3AuditEvent> before = [.. Enumerable.Range(0, 20).Select(i => ReadEvents.Decision(host.Scope, ReadEvents.Id(i), at: i))];
        await host.SeedAsync(before, Token);
        CommandScript writes = new();
        EfAuditWriter<AuditTestContext> writer = new(
            host.NewFactory(b => b.AddInterceptors(writes)), new EfAuditWriterOptions { AssertDurableCommit = true, CommandTimeout = patient, ResolutionTimeout = patient });
        EfAuditReader<AuditTestContext> reader = host.Reader(new EfAuditReaderOptions { ReadTimeout = patient });

        // The one command of the writer's that fails, before it reaches the database.
        int inserts = 0;
        writes.OnExecuting = (text, _) => text.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase) && Interlocked.Increment(ref inserts) == 7
            ? throw new InvalidOperationException("injected")
            : Task.CompletedTask;

        // A failed command of a read's: the reader's own commands, which a command interceptor does not see, meet a table of the same
        // name without their columns, made for this session alone.
        EfAuditReader<AuditTestContext> failed = ReadHost.Reader(host.NewFactory(b => b.AddInterceptors(new HiddenTable())), new EfAuditReaderOptions { ReadTimeout = patient });
        EfAuditReader<AuditTestContext> dropped = ReadHost.Reader(host.NewFactory(b => b.AddInterceptors(new DropOnOpen(host))), new EfAuditReaderOptions { ReadTimeout = patient });

        Task<AuditReceipt[]> writing = Task.Run(
            async () =>
            {
                AuditReceipt[] receipts = new AuditReceipt[20];
                for (int i = 0; i < receipts.Length; i++)
                {
                    receipts[i] = await writer.WriteAsync(ReadEvents.Decision(host.Scope, ReadEvents.Id(100 + i), at: 100 + i), Token);
                }

                return receipts;
            },
            Token);
        Task[] reading =
        [
            .. Enumerable.Range(0, 4).Select(_ => Task.Run(
                async () =>
                {
                    for (int i = 0; i < 8; i++)
                    {
                        using AuditRowPage rows = await reader.ReadRowsByTimeAsync(host.Scope, From, ReadEvents.At(20), cancellationToken: Token);
                        Assert.AreEqual((AuditReadStatus.Success, 20), (rows.Status, rows.Count));
                        AuditEventPage point = await reader.ReadEventAsync(host.Scope, ReadEvents.Id(i), Token);
                        Assert.AreEqual((AuditReadStatus.Success, 1), (point.Status, point.Events.Length));
                    }
                },
                Token)),
            Task.Run(
                async () =>
                {
                    for (int i = 0; i < 4; i++)
                    {
                        Assert.AreEqual(AuditReadStatus.StorageUnavailable, (await failed.ReadEventAsync(host.Scope, ReadEvents.Id(i), Token)).Status, "a failed command, the point lookup");
                        using AuditRowPage failedRows = await failed.ReadRowsByTimeAsync(host.Scope, From, To, cancellationToken: Token);
                        PageAssert.Refused(AuditReadStatus.StorageUnavailable, failedRows, "a failed command, rows");
                        using AuditRowPage rows = await dropped.ReadRowsByTimeAsync(host.Scope, From, To, cancellationToken: Token);
                        PageAssert.Refused(AuditReadStatus.StorageUnavailable, rows, "a dropped connection, rows");
                        AuditEventPage point = await dropped.ReadEventAsync(host.Scope, ReadEvents.Id(i), Token);
                        Assert.AreEqual(AuditReadStatus.StorageUnavailable, point.Status, "a dropped connection, the point lookup");
                        AuditEventPage events = await dropped.ReadEventsByOperationAsync(host.Scope, "op-1", cancellationToken: Token);
                        Assert.AreEqual(AuditReadStatus.StorageUnavailable, events.Status, "a dropped connection, validated");
                    }
                },
                Token),
        ];
        await Task.WhenAll(reading);
        AuditReceipt[] written = await writing;

        Assert.HasCount(19, written.Where(r => r.Status == AuditReceiptStatus.Committed && r.Reason == AuditReceiptReason.Retained).ToList());
        Assert.HasCount(1, written.Where(r => r.Status == AuditReceiptStatus.Unknown).ToList(), "the one injected fault, and nothing the reads caused");
        using AuditRowPage all = await reader.ReadRowsByTimeAsync(host.Scope, From, ReadEvents.At(1000), 1000, null, Token);
        Assert.AreEqual((AuditReadStatus.Success, 39), (all.Status, all.Count));
        Assert.AreEqual(0, reader.InFlightReads + failed.InFlightReads + dropped.InFlightReads);
    }

    // A temporary table hides the audit table from the session that made it, on both providers; Npgsql discards it when the
    // connection goes back to its pool.
    private sealed class HiddenTable : Microsoft.EntityFrameworkCore.Diagnostics.DbConnectionInterceptor
    {
        public override async Task ConnectionOpenedAsync(
            System.Data.Common.DbConnection connection,
            Microsoft.EntityFrameworkCore.Diagnostics.ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            await using System.Data.Common.DbCommand command = connection.CreateCommand();
            command.CommandText = "CREATE TEMPORARY TABLE web3_audit_events (hidden integer)";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    // Drops each connection as soon as it has opened: PostgreSQL's server ends the session, and a SQLite connection is closed.
    private sealed class DropOnOpen(ReadHost host) : Microsoft.EntityFrameworkCore.Diagnostics.DbConnectionInterceptor
    {
        public override async Task ConnectionOpenedAsync(
            System.Data.Common.DbConnection connection,
            Microsoft.EntityFrameworkCore.Diagnostics.ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (host is PostgresReadHost postgres)
            {
                await postgres.Pg.TerminateBackendAsync(((Npgsql.NpgsqlConnection)connection).ProcessID, cancellationToken);
            }
            else
            {
                await connection.CloseAsync();
            }
        }
    }

    // ---- cursors ----

    [TestMethod]
    [Timeout(Limit)]
    public async Task ACursor_SelectsOnlyAPositionInsideTheCallsOwnScope_AndIsRefusedByAnotherKindOfQuery()
    {
        await using ReadHost host = await NewHostAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader();
        string other = host.Scope + "2";
        await host.SeedAsync(
            [
                .. Enumerable.Range(0, 4).Select(i => ReadEvents.Decision(host.Scope, "a-" + i, at: i, item: i)),
                .. Enumerable.Range(0, 4).Select(i => ReadEvents.Decision(other, "b-" + i, at: i, item: i)),
            ],
            Token);

        using AuditRowPage byTime = await reader.ReadRowsByTimeAsync(host.Scope, From, To, 2, cancellationToken: Token);
        using AuditRowPage byOperation = await reader.ReadRowsByOperationAsync(host.Scope, "op-1", pageSize: 2, cancellationToken: Token);

        using (AuditRowPage rows = await reader.ReadRowsByTimeAsync(other, From, To, 10, byTime.NextCursor, Token))
        {
            // After (time 1, "a-1"), which in the other scope is before "b-1".
            CollectionAssert.AreEqual(new[] { "b-1", "b-2", "b-3" }, Enumerable.Range(0, rows.Count).Select(i => rows[i].GetEventId()).ToArray());
        }

        // Rows and validated events share the order, so they share its cursors.
        AuditEventPage events = await reader.ReadEventsByOperationAsync(host.Scope, "op-1", pageSize: 10, cursor: byOperation.NextCursor, cancellationToken: Token);
        CollectionAssert.AreEqual(new[] { "a-2", "a-3" }, events.Events.Select(e => e.EventId).ToArray());

        using AuditRowPage timeAsOperation = await reader.ReadRowsByOperationAsync(host.Scope, "op-1", pageSize: 2, cursor: byTime.NextCursor, cancellationToken: Token);
        PageAssert.Refused(AuditReadStatus.InvalidCursor, timeAsOperation);
        AuditEventPage operationAsTime = await reader.ReadEventsByTimeAsync(host.Scope, From, To, 2, byOperation.NextCursor, Token);
        PageAssert.Refused(AuditReadStatus.InvalidCursor, operationAsTime);
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task EventIdsThatCollationsOrderDifferently_AreEachWalkedOnce()
    {
        await using ReadHost host = await NewHostAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader();
        string[] ids = ["B1", "a1", "10", "9", "a_1", "a-1", "A1", "b1"];
        await host.SeedAsync(ids.Select(id => ReadEvents.Decision(host.Scope, id)), Token);

        List<string> walked = await Walk.RowsAsync(cursor => reader.ReadRowsByTimeAsync(host.Scope, From, To, 1, cursor, Token), 1);
        CollectionAssert.AreEqual(ids.Order(StringComparer.Ordinal).ToArray(), walked, "both schemas order the key columns by bytes");
    }

    // ---- damaged and hostile rows ----

    // At most 64 characters, so PostgreSQL's columns hold it, and 65 bytes, one over what an identifier may have.
    private static readonly string OneByteTooLong = new string('\u00E9', 32) + "a";

    // A value no row of this package can hold, per column: the row is refused, not shown.
    private static readonly (string Column, object? Value)[] Damage =
    [
        ("producer", string.Empty), ("producer", new string('p', 65)), ("attempt_id", new string('a', 65)), ("event_id_in_list", new string('e', 65)),
        ("operation_id_in_time", new string('o', 65)), ("parent_event_id", string.Empty), ("parent_event_id", new string('q', 65)),
        ("kind", "Decision"), ("kind", "nothing"), ("disposition", "permit"), ("outcome", "done"), ("content_fingerprint", "00000000000000AB"),
        ("content_fingerprint", "000000000000000g"), ("observed_at_ms_in_operation", -1L), ("observed_at_ms_in_operation", 999_999_999_999_999L),
        ("item_ordinal_in_time", -1L), ("schema_version", 0), ("producer", OneByteTooLong), ("attempt_id", OneByteTooLong),
        ("event_id_in_list", OneByteTooLong), ("operation_id_in_time", OneByteTooLong), ("parent_event_id", OneByteTooLong),
    ];

    // Values that only SQLite, which types no column strictly, stores at all.
    private static readonly (string Column, object? Value)[] SqliteDamage =
    [
        ("item_ordinal_in_time", "zero"), ("item_ordinal_in_time", 4_294_967_296L), ("action_withheld", 2L), ("action_withheld", "yes"),
        ("schema_version", "one"), ("schema_version", 1.5), ("observed_at_ms_in_operation", "now"),
    ];

    [TestMethod]
    [Timeout(Limit)]
    public async Task ARowThatNoWriterCouldHaveStored_FailsTheReadAsCorrupt_AndNothingOfThePageIsReturned()
    {
        await using ReadHost host = await NewHostAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader();
        (string Column, object? Value)[] damage = host.IsPostgres ? Damage : [.. Damage, .. SqliteDamage];
        for (int i = 0; i < damage.Length; i++)
        {
            (string name, object? value) = damage[i];
            string column = name.Replace("_in_list", string.Empty).Replace("_in_time", string.Empty).Replace("_in_operation", string.Empty);

            // A column that is a filter of one query is damaged where it is only data: in another query.
            string scope = host.Scope + "-" + i;
            await host.SeedAsync([ReadEvents.Decision(scope, "evt-0", at: 1), ReadEvents.Decision(scope, "evt-1", at: 2, item: 1, parent: "evt-0")], Token);

            // PostgreSQL's columns refuse more than 64 characters, so those values run on SQLite only. A value of fewer characters and
            // more than 64 bytes is stored by both.
            if (host.IsPostgres && value is string { Length: > 64 })
            {
                continue;
            }

            await host.TamperAsync(scope, "evt-1", column, value, Token);
            string id = column == "event_id" ? (string)value! : "evt-1";

            // A time outside the range would leave the row out of a time page, so that column is damaged for the other queries only.
            if (column != "observed_at_ms")
            {
                using AuditRowPage byTime = await reader.ReadRowsByTimeAsync(scope, From, To, cancellationToken: Token);
                PageAssert.Refused(AuditReadStatus.CorruptRecord, byTime, "the sound row before the damaged one is not returned either: " + name);
            }

            using AuditRowPage rows = column == "event_id"
                ? await reader.ReadRowsByOperationAsync(scope, "op-1", cancellationToken: Token)
                : await reader.ReadRowAsync(scope, id, Token);
            PageAssert.Refused(AuditReadStatus.CorruptRecord, rows, name);
        }
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task ARowWhoseEventIdNoCursorCouldCarry_FailsThePageThatWouldNeedOne()
    {
        await using ReadHost host = await NewHostAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader();
        await host.SeedAsync([ReadEvents.Decision(host.Scope, "evt-0", at: 1), ReadEvents.Decision(host.Scope, "evt-1", at: 2)], Token);
        await host.TamperAsync(host.Scope, "evt-0", "event_id", "not an identifier", Token);

        using AuditRowPage first = await reader.ReadRowsByTimeAsync(host.Scope, From, To, 1, cancellationToken: Token);
        using AuditRowPage whole = await reader.ReadRowsByTimeAsync(host.Scope, From, To, 2, cancellationToken: Token);

        PageAssert.Refused(AuditReadStatus.CorruptRecord, first, "a walk could not go on from it");
        Assert.AreEqual((AuditReadStatus.Success, 2), (whole.Status, whole.Count), "a page that needs no cursor shows the stored text");
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task ACursorFromBeforeTheTimeRange_StartsAtTheRange_AndOneFromAfterItFindsNothing()
    {
        await using ReadHost host = await NewHostAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader();
        await host.SeedAsync(Enumerable.Range(0, 10).Select(i => ReadEvents.Decision(host.Scope, ReadEvents.Id(i), at: i)), Token);
        using AuditRowPage early = await reader.ReadRowsByTimeAsync(host.Scope, From, To, 2, cancellationToken: Token);
        using AuditRowPage late = await reader.ReadRowsByTimeAsync(host.Scope, From, To, 8, cancellationToken: Token);

        using AuditRowPage inRange = await reader.ReadRowsByTimeAsync(host.Scope, ReadEvents.At(5), ReadEvents.At(8), 10, early.NextCursor, Token);
        using AuditRowPage past = await reader.ReadRowsByTimeAsync(host.Scope, From, ReadEvents.At(3), 10, late.NextCursor, Token);

        Assert.AreEqual(AuditReadStatus.Success, inRange.Status);
        CollectionAssert.AreEqual(new[] { ReadEvents.Id(5), ReadEvents.Id(6), ReadEvents.Id(7) }, Enumerable.Range(0, inRange.Count).Select(i => inRange[i].GetEventId()).ToArray());
        Assert.AreEqual((AuditReadStatus.Success, 0), (past.Status, past.Count));
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task ARowOfALaterSchema_IsNotInterpreted_OnAnyPath()
    {
        await using ReadHost host = await NewHostAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader();
        await host.SeedAsync([ReadEvents.Decision(host.Scope, "evt-0")], Token);
        await host.TamperAsync(host.Scope, "evt-0", "schema_version", 2, Token);
        await host.TamperAsync(host.Scope, "evt-0", "kind", "a later kind", Token);

        using AuditRowPage point = await reader.ReadRowAsync(host.Scope, "evt-0", Token);
        using AuditRowPage page = await reader.ReadRowsByTimeAsync(host.Scope, From, To, cancellationToken: Token);
        AuditEventPage validated = await reader.ReadEventAsync(host.Scope, "evt-0", Token);
        AuditEventPage validatedPage = await reader.ReadEventsByOperationAsync(host.Scope, "op-1", cancellationToken: Token);

        PageAssert.Refused(AuditReadStatus.UnsupportedSchemaVersion, point);
        PageAssert.Refused(AuditReadStatus.UnsupportedSchemaVersion, page);
        PageAssert.Refused(AuditReadStatus.UnsupportedSchemaVersion, validated);
        PageAssert.Refused(AuditReadStatus.UnsupportedSchemaVersion, validatedPage);
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task AColumnThatDisagreesWithTheRecord_IsCorrupt_OnBothValidatedPaths()
    {
        await using ReadHost host = await NewHostAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader();

        // Each value is a legal one that the record does not hold. A filter column of a query is read by another query.
        (string Column, object? Value)[] changes =
        [
            ("producer", "another.producer"), ("operation_id", "op-9"), ("item_ordinal", 7), ("attempt_id", "attempt-9"), ("kind", "verification"),
            ("observed_at_ms", ReadEvents.At(500).ToUnixTimeMilliseconds()), ("parent_event_id", "evt-other"), ("parent_event_id", null),
            ("disposition", "allow"), ("disposition", null), ("outcome", "failed"), ("action_withheld", false),
            ("content_fingerprint", "0123456789abcdef"), ("event_id", "evt-renamed"),
        ];
        for (int i = 0; i < changes.Length; i++)
        {
            (string column, object? value) = changes[i];
            string scope = host.Scope + "-" + i;
            Web3AuditEvent entry = ReadEvents.Decision(scope, "evt-1", at: 2, parent: "evt-0");
            await host.SeedAsync([entry], Token);
            await host.TamperAsync(scope, "evt-1", column, value, Token);

            string id = column == "event_id" ? (string)value! : "evt-1";
            string operation = column == "operation_id" ? (string)value! : "op-1";
            AuditEventPage point = await reader.ReadEventAsync(scope, id, Token);
            AuditEventPage byTime = await reader.ReadEventsByTimeAsync(scope, From, To, cancellationToken: Token);
            AuditEventPage byOperation = await reader.ReadEventsByOperationAsync(scope, operation, cancellationToken: Token);

            foreach (AuditEventPage page in new[] { point, byTime, byOperation })
            {
                PageAssert.Refused(AuditReadStatus.CorruptRecord, page, $"{column} = {value}");
            }
        }
    }

    // The record and its fingerprint are another scope's and every other column is the caller's own. The record is sound and agrees with
    // every column but the scope, so only the comparison of its scope with the requested one keeps the other scope's event back.
    [TestMethod]
    [Timeout(Limit)]
    public async Task AnotherScopesRecordWithItsFingerprint_IsNeverReturned_OnAnyValidatedPath()
    {
        await using ReadHost host = await NewHostAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader();
        string mine = host.Scope + "-mine";
        string theirs = host.Scope + "-theirs";
        await host.SeedAsync([ReadEvents.Decision(mine, "evt-1", at: 1), ReadEvents.Decision(theirs, "evt-1", at: 1)], Token);
        Assert.AreEqual(1, await host.ExecuteAsync(
            "UPDATE web3_audit_events SET (record, content_fingerprint) = (SELECT record, content_fingerprint FROM web3_audit_events WHERE scope = @theirs) WHERE scope = @mine",
            Token, ("@mine", mine), ("@theirs", theirs)));
        using AuditRowPage rows = await reader.ReadRowAsync(mine, "evt-1", Token);
        Assert.AreEqual(AuditReadStatus.Success, rows.Status, "the columns alone are sound");

        AuditEventPage point = await reader.ReadEventAsync(mine, "evt-1", Token);
        AuditEventPage byTime = await reader.ReadEventsByTimeAsync(mine, From, To, cancellationToken: Token);
        AuditEventPage byOperation = await reader.ReadEventsByOperationAsync(mine, "op-1", cancellationToken: Token);

        foreach (AuditEventPage page in new[] { point, byTime, byOperation })
        {
            PageAssert.Refused(AuditReadStatus.CorruptRecord, page);
        }
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task ADamagedRecord_IsCorruptOnTheValidatedPaths_AndRowsDoNotReadIt()
    {
        await using ReadHost host = await NewHostAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader();
        string scope = host.Scope;
        Web3AuditEvent entry = ReadEvents.Decision(scope, "evt-1", at: 2);
        await host.SeedAsync([ReadEvents.Decision(scope, "evt-0", at: 1), entry], Token);
        string record = Web3AuditRecordText(entry);
        (string Name, string Record)[] damaged =
        [
            ("another scope's record", record.Replace("\"scope\":\"" + scope + "\"", "\"scope\":\"" + scope + "2\"")),
            ("truncated", record[..^1]),
            ("trailing space", record + " "),
            ("empty", string.Empty),
            ("over 4,096 bytes", record + new string(' ', 4097 - Encoding.UTF8.GetByteCount(record))),
            ("far over 4,096 bytes", new string('x', 100_000)),
            ("a later record version under a current column", "{\"v\":2" + record[6..]),
            ("reordered members", record.Replace("\"item\":0,\"attemptId\":\"attempt-1\"", "\"attemptId\":\"attempt-1\",\"item\":0")),
            ("another finding", record.Replace("CODE_1", "CODE_2")),
            ("another time", record.Replace("\"observedAt\":", "\"observedAt\":1")),
        ];

        // PostgreSQL text holds no NUL. SQLite's does, and a provider that stopped at it would hand the parser a canonical record.
        if (!host.IsPostgres)
        {
            damaged = [.. damaged, ("text after a NUL", record + "\0more")];
        }

        foreach ((string name, string text) in damaged)
        {
            Assert.AreNotEqual(record, text, name);
            await host.TamperAsync(scope, "evt-1", "record", text, Token);

            AuditEventPage point = await reader.ReadEventAsync(scope, "evt-1", Token);
            AuditEventPage page = await reader.ReadEventsByTimeAsync(scope, From, To, cancellationToken: Token);

            PageAssert.Refused(AuditReadStatus.CorruptRecord, point, name);
            PageAssert.Refused(AuditReadStatus.CorruptRecord, page, "the sound row before it is not returned either: " + name);
            using AuditRowPage rows = await reader.ReadRowAsync(scope, "evt-1", Token);
            Assert.AreEqual(AuditReadStatus.Success, rows.Status, name);
        }
    }

    // Version 0.1.0 accepts the Hangul fillers, so a table it wrote can hold one, and no event can be built with one now. The row is
    // made from the same event with a visible letter of the same UTF-8 length, which is then replaced in every column and in the
    // record, and the fingerprint is that of the new record: what 0.1.0 stores for that event.
    private const string Visible = "\u3163";

    private static Web3AuditRecord StoredWith(Web3AuditEvent visible, string letter)
    {
        Web3AuditRecord row = Web3AuditRecord.From(visible);
        string record = row.Record.Replace(Visible, letter, StringComparison.Ordinal);
        return new Web3AuditRecord
        {
            Scope = row.Scope.Replace(Visible, letter, StringComparison.Ordinal),
            EventId = row.EventId.Replace(Visible, letter, StringComparison.Ordinal),
            Producer = row.Producer.Replace(Visible, letter, StringComparison.Ordinal),
            OperationId = row.OperationId.Replace(Visible, letter, StringComparison.Ordinal),
            ItemOrdinal = row.ItemOrdinal,
            AttemptId = row.AttemptId.Replace(Visible, letter, StringComparison.Ordinal),
            Kind = row.Kind,
            ObservedAtUnixMilliseconds = row.ObservedAtUnixMilliseconds,
            ParentEventId = row.ParentEventId?.Replace(Visible, letter, StringComparison.Ordinal),
            Disposition = row.Disposition,
            Outcome = row.Outcome,
            ActionWithheld = row.ActionWithheld,
            ContentFingerprint = Fnv.Hash64(Encoding.UTF8.GetBytes(record)).ToString("x16", CultureInfo.InvariantCulture),
            SchemaVersion = row.SchemaVersion,
            Record = record,
        };
    }

    private async Task StoreAsync(ReadHost host, Web3AuditRecord row)
    {
        await using AuditTestContext context = host.NewFactory().CreateDbContext();
        context.Add(row);
        await context.SaveChangesAsync(Token);
    }

    [TestMethod]
    [Timeout(Limit)]
    [DataRow(0x115F)]
    [DataRow(0x1160)]
    [DataRow(0x3164)]
    [DataRow(0xFFA0)]
    public async Task ARowStoredWithAHangulFiller_IsCorruptOnTheValidatedPaths_AndRowPagesStillReturnIt(int codePoint)
    {
        TestEnv.RequireNonAsciiIdentifiers();
        await using ReadHost host = await NewHostAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader();
        string filler = char.ConvertFromUtf32(codePoint);
        string[] fields = ["eventId", "operationId", "producer", "attemptId", "parentEventId", "requestReference", "expectationReference",
            "policyReference", "factsReference", "engineReference", "packReference", "evidenceReferences"];
        for (int i = 0; i < fields.Length; i++)
        {
            string field = fields[i];
            string scope = host.Scope + "-" + i;
            EventSpec sound = EventSpec.Decision() with { Scope = scope, EventId = "evt-0", OperationId = "op-1" };
            EventSpec odd = sound with { EventId = "evt-1", ObservedAt = sound.ObservedAt.AddMilliseconds(1), ItemOrdinal = 1 };
            string value = "x" + Visible;
            odd = field == "evidenceReferences" ? odd with { EvidenceReferences = [value] } : odd.WithField(field, value);
            DateTimeOffset from = sound.ObservedAt;
            DateTimeOffset to = from.AddSeconds(1);

            // The control: built this way with the visible letter, the row is read as its event.
            EventSpec control = odd with { Scope = scope + "-control" };
            await StoreAsync(host, StoredWith(control.Build(), Visible));
            AuditEventPage faithful = await reader.ReadEventsByTimeAsync(control.Scope!, from, to, cancellationToken: Token);
            Assert.AreEqual(control.Build(), faithful.Events.Single(), field);

            Web3AuditRecord row = StoredWith(odd.Build(), filler);
            await host.SeedAsync([sound.Build()], Token);
            await StoreAsync(host, row);

            using AuditRowPage byTime = await reader.ReadRowsByTimeAsync(scope, from, to, cancellationToken: Token);
            Assert.AreEqual((AuditReadStatus.Success, 2), (byTime.Status, byTime.Count), field);
            PageAssert.Refused(AuditReadStatus.CorruptRecord, await reader.ReadEventsByTimeAsync(scope, from, to, cancellationToken: Token), "the sound row is not returned either: " + field);
            if (field == "eventId")
            {
                Assert.AreEqual(row.EventId, byTime[1].GetEventId());
                Assert.AreEqual("eventId", (await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await reader.ReadRowAsync(scope, row.EventId, Token))).ParamName);
                Assert.AreEqual("eventId", (await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await reader.ReadEventAsync(scope, row.EventId, Token))).ParamName);
            }
            else
            {
                using AuditRowPage point = await reader.ReadRowAsync(scope, "evt-1", Token);
                Assert.AreEqual((AuditReadStatus.Success, 1), (point.Status, point.Count), field);
                PageAssert.Refused(AuditReadStatus.CorruptRecord, await reader.ReadEventAsync(scope, "evt-1", Token), field);
            }

            if (field == "operationId")
            {
                Assert.AreEqual(row.OperationId, byTime[1].GetOperationId());
                Assert.AreEqual("operationId", (await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await reader.ReadRowsByOperationAsync(scope, row.OperationId, cancellationToken: Token))).ParamName);
                Assert.AreEqual("operationId", (await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await reader.ReadEventsByOperationAsync(scope, row.OperationId, cancellationToken: Token))).ParamName);
            }
            else
            {
                using AuditRowPage byOperation = await reader.ReadRowsByOperationAsync(scope, "op-1", cancellationToken: Token);
                Assert.AreEqual((AuditReadStatus.Success, 2), (byOperation.Status, byOperation.Count), field);
                PageAssert.Refused(AuditReadStatus.CorruptRecord, await reader.ReadEventsByOperationAsync(scope, "op-1", cancellationToken: Token), field);
            }
        }
    }

    // A row page can return such an event ID, but no cursor can hold it, and the reader takes no cursor that does.
    [TestMethod]
    [Timeout(Limit)]
    public async Task ARowPageCannotEndOnAnEventIdWithAHangulFiller_AndACursorHoldingOneIsInvalid()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        await using ReadHost host = await NewHostAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader();
        Web3AuditRecord row = StoredWith(ReadEvents.Decision(host.Scope, "evt-1" + Visible, at: 2), "\u3164");
        await host.SeedAsync([ReadEvents.Decision(host.Scope, "evt-0", at: 1), ReadEvents.Decision(host.Scope, "evt-2", at: 3)], Token);
        await StoreAsync(host, row);

        using AuditRowPage endsOnIt = await reader.ReadRowsByTimeAsync(host.Scope, From, To, 2, cancellationToken: Token);
        using AuditRowPage holdsIt = await reader.ReadRowsByTimeAsync(host.Scope, From, To, 3, cancellationToken: Token);

        PageAssert.Refused(AuditReadStatus.CorruptRecord, endsOnIt);
        Assert.AreEqual((AuditReadStatus.Success, 3), (holdsIt.Status, holdsIt.Count));

        // The cursor 0.1.0 writes for a page by time that ends on the row: version 1, order 2, the time and the event ID.
        byte[] position = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(position, row.ObservedAtUnixMilliseconds);
        string cursor = System.Buffers.Text.Base64Url.EncodeToString([1, 2, .. position, .. Encoding.UTF8.GetBytes(row.EventId)]);
        using AuditRowPage from = await reader.ReadRowsByTimeAsync(host.Scope, From, To, 2, cursor, Token);
        PageAssert.Refused(AuditReadStatus.InvalidCursor, from);

        Assert.AreEqual("scope", (await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await reader.ReadRowsByTimeAsync("tenant\u3164", From, To, cancellationToken: Token))).ParamName);
    }

    private static string Web3AuditRecordText(Web3AuditEvent entry)
    {
        byte[] bytes = new byte[entry.GetCanonicalEncodedSize()];
        return Encoding.UTF8.GetString(bytes, 0, AuditCanonicalEncoder.Write(entry, bytes));
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task TheLargestEvents_AreReadWholeAndValidated()
    {
        await using ReadHost host = await NewHostAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader();
        // The largest event with 64-byte identifiers, in ASCII and, where the runtime admits them, in four-byte letters.
        // Letters outside the hexadecimal digits, which the identifier rule would take for a hash.
        string Ascii(char c) => new(c, 64);
        List<Web3AuditEvent> events =
        [
            (MaximalEvents.Spec() with
            {
                Scope = Ascii('s'), Producer = Ascii('p'), EventId = Ascii('v'), OperationId = Ascii('o'), AttemptId = Ascii('t'), ParentEventId = Ascii('q'),
                RequestReference = Ascii('r'), ExpectationReference = Ascii('x'), PolicyReference = Ascii('y'), FactsReference = Ascii('z'),
                EngineReference = Ascii('g'), PackReference = Ascii('h'), EvidenceReferences = [.. "ijklmnsu".Select(Ascii)],
            }).Build(),
        ];
        if (TestEnv.RuntimeCanNormalise)
        {
            events.Add(MaximalEvents.Spec().Build());
        }

        await host.SeedAsync(events, Token);
        foreach (Web3AuditEvent expected in events)
        {
            using AuditRowPage rows = await reader.ReadRowAsync(expected.Scope, expected.EventId, Token);
            Assert.AreEqual(AuditReadStatus.Success, rows.Status);
            AssertRow(expected, rows[0]);
            AuditEventPage validated = await reader.ReadEventAsync(expected.Scope, expected.EventId, Token);
            Assert.AreEqual(expected, Assert.ContainsSingle(validated.Events));
            AuditEventPage page = await reader.ReadEventsByOperationAsync(expected.Scope, expected.OperationId, cancellationToken: Token);
            Assert.AreEqual(expected, Assert.ContainsSingle(page.Events));
        }
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task APageOfLongIdentifiers_OutgrowsItsFirstBuffer_AndKeepsEveryRowsText()
    {
        await using ReadHost host = await NewHostAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader();
        string Long(char c, int i) => new string(c, 60) + i.ToString("D4", System.Globalization.CultureInfo.InvariantCulture);
        List<Web3AuditEvent> events =
        [
            .. Enumerable.Range(0, 300).Select(i => new Web3AuditEvent(
                Web3AuditEventKind.Decision, host.Scope, Long('p', i), Long('v', i), Long('o', 0), 0, Long('t', i), ReadEvents.At(1),
                parentEventId: Long('q', i), disposition: AuditDisposition.Allow)),
        ];
        await host.SeedAsync(events, Token);

        // The buffer is sized for rows a third this long, so it grows while the page fills.
        using AuditRowPage rows = await reader.ReadRowsByOperationAsync(host.Scope, Long('o', 0), pageSize: 300, cancellationToken: Token);

        Assert.AreEqual(300, rows.Count);
        for (int i = 0; i < 300; i++)
        {
            AssertRow(events[i], rows[i]);
        }
    }

    // ---- hostile but valid identifiers ----

    [TestMethod]
    [Timeout(Limit)]
    public async Task HostileButValidScopes_EachReadTheirOwnRowsOnly()
    {
        await using ReadHost host = await NewHostAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader();
        string run = host.Scope[^4..];
        List<string> scopes = [run + "a", run + "A", run + "a.b", run + "a_b", run + "a:b", run + "a-b", run + "a--", run + new string('z', 64 - run.Length), run + "0"];
        if (TestEnv.RuntimeCanNormalise)
        {
            scopes.AddRange([run + "\u00E9", run + "\u0394\u03BF\u03BA", run + "\u4E2D\u6587", run + "\U00020000", run + "\u0663", run + "\uFF41"]);
        }

        await host.SeedAsync(scopes.Select(s => ReadEvents.Decision(s, "evt-1")), Token);

        foreach (string scope in scopes)
        {
            using AuditRowPage point = await reader.ReadRowAsync(scope, "evt-1", Token);
            using AuditRowPage byTime = await reader.ReadRowsByTimeAsync(scope, From, To, cancellationToken: Token);
            AuditEventPage byOperation = await reader.ReadEventsByOperationAsync(scope, "op-1", cancellationToken: Token);
            Assert.AreEqual(1, point.Count, scope);
            Assert.AreEqual(1, byTime.Count, scope);
            Assert.AreEqual(scope, point[0].Scope);
            Assert.AreEqual(scope, Assert.ContainsSingle(byOperation.Events).Scope);
        }
    }

    [TestMethod]
    [Timeout(Limit)]
    public async Task SqlTextAsAScope_PastTheArgumentChecks_IsAValueThatMatchesNothing()
    {
        await using ReadHost host = await NewHostAsync();
        EfAuditReader<AuditTestContext> reader = host.Reader();
        await host.SeedAsync([ReadEvents.Decision(host.Scope, "evt-1")], Token);
        const string Hostile = "x' OR '1'='1";
        foreach (AuditQueryShape shape in Enum.GetValues<AuditQueryShape>())
        {
            EfAuditReader<AuditTestContext>.Request request = new(
                shape,
                new AuditReadFilter(Hostile) { EventId = Hostile, OperationId = Hostile, MinItemOrdinal = 0, MaxItemOrdinal = int.MaxValue, FirstMillisecond = 0, LastMillisecond = 1_000_000 },
                10)
            {
                AfterEventId = Hostile,
            };

            using AuditRowPage rows = await reader.ReadRowsAsync(request, Token);

            Assert.AreEqual(AuditReadStatus.Success, rows.Status, shape.ToString());
            Assert.AreEqual(0, rows.Count, shape.ToString());
        }

        Assert.AreEqual(1L, Convert.ToInt64(await host.ScalarAsync("SELECT COUNT(*) FROM web3_audit_events WHERE scope = @scope", Token, ("@scope", host.Scope)), System.Globalization.CultureInfo.InvariantCulture));
    }
}

[TestClass]
public sealed class EfAuditReaderSqliteTests : EfAuditReaderContractTests
{
    private protected override Task<ReadHost> NewHostAsync() => Task.FromResult<ReadHost>(new SqliteReadHost());

    // SQLite converts a BLOB to text on reading but orders every BLOB after every text, so a cursor made from the converted event
    // ID would sit before its own row for ever.
    [TestMethod]
    [Timeout(60_000)]
    public async Task ABlobInATextColumn_IsCorrupt_AndAWalkOverItEnds()
    {
        CancellationToken token = TestContext.CancellationToken;
        await using SqliteReadHost host = new();
        EfAuditReader<AuditTestContext> reader = host.Reader();
        string[] columns = ["event_id", "producer", "operation_id", "attempt_id", "kind", "parent_event_id", "disposition", "outcome", "content_fingerprint", "record"];
        foreach (string column in columns)
        {
            string scope = "tenant-" + column.Replace('_', '-');
            await host.SeedAsync(Enumerable.Range(0, 3).Select(i => ReadEvents.Decision(scope, "evt-" + i, at: i, item: i, parent: "evt-p")), token);
            string blob = column == "outcome" ? "CAST('failed' AS BLOB)" : $"CAST({column} AS BLOB)";
            Assert.AreEqual(1, await host.ExecuteAsync($"UPDATE web3_audit_events SET {column} = {blob} WHERE scope = @scope AND event_id = 'evt-1'", token, ("@scope", scope)));
            DateTimeOffset from = ReadEvents.At(0);
            DateTimeOffset to = ReadEvents.At(10);

            // operation_id is what a by-operation read filters on, so a BLOB there is not matched rather than read.
            foreach (bool byOperation in column == "operation_id" ? [false] : new[] { false, true })
            {
                async ValueTask<(AuditReadStatus, string?)> Rows(string? cursor)
                {
                    using AuditRowPage page = byOperation
                        ? await reader.ReadRowsByOperationAsync(scope, "op-1", 1, cursor, cancellationToken: token)
                        : await reader.ReadRowsByTimeAsync(scope, from, to, 1, cursor, token);
                    return (page.Status, page.Status == AuditReadStatus.Success ? page.NextCursor : null);
                }

                async ValueTask<(AuditReadStatus, string?)> Events(string? cursor)
                {
                    AuditEventPage page = byOperation
                        ? await reader.ReadEventsByOperationAsync(scope, "op-1", 1, cursor, cancellationToken: token)
                        : await reader.ReadEventsByTimeAsync(scope, from, to, 1, cursor, token);
                    return (page.Status, page.Status == AuditReadStatus.Success ? page.NextCursor : null);
                }

                foreach ((bool validated, Func<string?, ValueTask<(AuditReadStatus, string?)>> read) in new[] { (false, (Func<string?, ValueTask<(AuditReadStatus, string?)>>)Rows), (true, Events) })
                {
                    AuditReadStatus status;
                    string? cursor = null;
                    int pages = 0;
                    do
                    {
                        (status, cursor) = await read(cursor);
                        Assert.IsLessThan(6, ++pages, $"{column}: the walk does not end");
                    }
                    while (cursor is not null);

                    // Rows do not read the record.
                    Assert.AreEqual(column == "record" && !validated ? AuditReadStatus.Success : AuditReadStatus.CorruptRecord, status, $"{column}, validated {validated}");
                }
            }
        }
    }
}

[TestClass]
[TestCategory(PostgresFixture.Category)]
public sealed class EfAuditReaderPostgresTests : EfAuditReaderContractTests
{
    private protected override async Task<ReadHost> NewHostAsync() => await PostgresReadHost.CreateAsync(typeof(EfAuditReaderPostgresTests), TestContext.CancellationToken);
}
