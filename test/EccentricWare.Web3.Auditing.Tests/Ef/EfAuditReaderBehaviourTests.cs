using System.Collections.Concurrent;
using System.Data.Common;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// Admission, cancellation, the timeout, storage failures, the commands the reader sends and the models it follows, on SQLite. No
/// test depends on how long anything takes: a wait ends only when its token is cancelled or the test releases it.
/// </summary>
[TestClass]
public sealed class EfAuditReaderBehaviourTests
{
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Token => TestContext.CancellationToken;

    private static DateTimeOffset From => ReadEvents.At(0);

    private static DateTimeOffset To => ReadEvents.At(1000);

    private static async Task<SqliteReadHost> SeededAsync(CancellationToken token, int rows = 3)
    {
        SqliteReadHost host = new();
        await host.SeedAsync(Enumerable.Range(0, rows).Select(i => ReadEvents.Decision("tenant-a", ReadEvents.Id(i), at: i)), token);
        return host;
    }

    // Holds every connection that opens until the test releases it, and counts them. The semaphore never creates a wait handle.
#pragma warning disable CA1001
    private sealed class OpenGate : DbConnectionInterceptor
#pragma warning restore CA1001
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SemaphoreSlim _arrived = new(0);

        public bool Held { get; set; } = true;

        public Task ArrivedAsync(CancellationToken token) => _arrived.WaitAsync(token);

        public void Release() => _release.TrySetResult();

        public Action? OnOpening { get; set; }

        /// <summary>Thrown by every opening, when set.</summary>
        public Exception? Fault { get; set; }

        public override async ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Fault is not null)
            {
                throw Fault;
            }

            if (Held)
            {
                _arrived.Release();
                OnOpening?.Invoke();
                await _release.Task.WaitAsync(cancellationToken);
            }

            return result;
        }
    }

    private static async Task<AuditReadStatus> StatusAsync(EfAuditReader<AuditTestContext> reader, CancellationToken token, string id = "evt-000000")
    {
        using AuditRowPage page = await reader.ReadRowAsync("tenant-a", id, token);
        return page.Status;
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ReadsThatArriveTogether_AreNeverAdmittedBeyondTheLimit() =>
        AdmissionBurst.AssertOneCallOfEveryBurstIsAdmitted(factory =>
        {
            EfAuditReader<AuditTestContext> reader = ReadHost.Reader(factory, new EfAuditReaderOptions { MaxConcurrentReads = 1, MaxWaitingReads = 0 });
            return async () => (await reader.ReadEventAsync("tenant-a", "evt-000000", CancellationToken.None)).Status == AuditReadStatus.Saturated;
        });

    [TestMethod]
    [Timeout(60_000)]
    public async Task AReadBeyondBothLimits_IsSaturated_AndCreatesNoContext()
    {
        await using SqliteReadHost host = await SeededAsync(Token);
        OpenGate gate = new();
        TestContextFactory factory = host.NewFactory(b => b.AddInterceptors(gate));
        EfAuditReader<AuditTestContext> reader = ReadHost.Reader(factory, new EfAuditReaderOptions { MaxConcurrentReads = 2, MaxWaitingReads = 1, ReadTimeout = TimeSpan.FromSeconds(60) });

        Task<AuditReadStatus>[] held = [StatusAsync(reader, Token), StatusAsync(reader, Token), StatusAsync(reader, Token)];
        try
        {
            await gate.ArrivedAsync(Token);
            await gate.ArrivedAsync(Token);
            Assert.AreEqual(3, reader.InFlightReads);
            Assert.AreEqual(2, factory.Creates, "the third waits for a slot, with no context");

            Assert.AreEqual(AuditReadStatus.Saturated, await StatusAsync(reader, Token));
            AuditEventPage validated = await reader.ReadEventAsync("tenant-a", "evt-000000", Token);
            Assert.AreEqual(AuditReadStatus.Saturated, validated.Status);
            Assert.IsEmpty(validated.Events);
            using AuditRowPage page = await reader.ReadRowsByTimeAsync("tenant-a", From, To, cancellationToken: Token);
            Assert.AreEqual(AuditReadStatus.Saturated, page.Status);
            Assert.AreEqual(2, factory.Creates, "a refused read creates no context");
        }
        finally
        {
            gate.Release();
        }

        CollectionAssert.AreEqual(Enumerable.Repeat(AuditReadStatus.Success, 3).ToArray(), await Task.WhenAll(held));
        Assert.AreEqual(0, reader.InFlightReads);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ATokenCancelledBeforeTheRead_IsCancelled_WithNoContext()
    {
        TestContextFactory factory = new(_ => Assert.Fail("a context was created"));
        EfAuditReader<AuditTestContext> reader = ReadHost.Reader(factory);
        CancellationToken cancelled = new(canceled: true);

        using AuditRowPage rows = await reader.ReadRowsByOperationAsync("tenant-a", "op-1", cancellationToken: cancelled);
        AuditEventPage events = await reader.ReadEventAsync("tenant-a", "evt-1", cancelled);

        Assert.AreEqual(AuditReadStatus.Cancelled, rows.Status);
        Assert.AreEqual(AuditReadStatus.Cancelled, events.Status);
        Assert.AreEqual(0, factory.Creates);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task CancellationWhileWaitingForASlot_IsCancelled_AndTheTimeoutWhileWaiting_IsTimeout()
    {
        await using SqliteReadHost host = await SeededAsync(Token);
        OpenGate gate = new();
        TestContextFactory factory = host.NewFactory(b => b.AddInterceptors(gate));
        EfAuditReader<AuditTestContext> patient = ReadHost.Reader(factory, new EfAuditReaderOptions { MaxConcurrentReads = 1, ReadTimeout = TimeSpan.FromSeconds(60) });
        EfAuditReader<AuditTestContext> hasty = ReadHost.Reader(factory, new EfAuditReaderOptions { MaxConcurrentReads = 1, ReadTimeout = TimeSpan.FromMilliseconds(50) });

        using CancellationTokenSource caller = new();
        Task<AuditReadStatus> running = StatusAsync(patient, Token);
        try
        {
            await gate.ArrivedAsync(Token);
            Task<AuditReadStatus> waiting = StatusAsync(patient, caller.Token);
            Assert.IsFalse(waiting.IsCompleted);
            await caller.CancelAsync();
            Assert.AreEqual(AuditReadStatus.Cancelled, await waiting);
            Assert.AreEqual(1, patient.InFlightReads);

            // The other reader has its own slot: its first read holds it until its timeout, the second times out waiting.
            Task<AuditReadStatus> first = StatusAsync(hasty, Token);
            Task<AuditReadStatus> second = StatusAsync(hasty, Token);
            CollectionAssert.AreEqual(new[] { AuditReadStatus.Timeout, AuditReadStatus.Timeout }, await Task.WhenAll(first, second));
            Assert.AreEqual(0, hasty.InFlightReads);
        }
        finally
        {
            gate.Release();
        }

        Assert.AreEqual(AuditReadStatus.Success, await running);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task CancellationAndTheTimeoutDuringTheRead_AreTold_Apart_AndTheSlotIsGivenBack()
    {
        await using SqliteReadHost host = await SeededAsync(Token);
        using CancellationTokenSource caller = new();
        OpenGate gate = new() { OnOpening = caller.Cancel };
        TestContextFactory factory = host.NewFactory(b => b.AddInterceptors(gate));

        EfAuditReader<AuditTestContext> reader = ReadHost.Reader(factory, new EfAuditReaderOptions { MaxConcurrentReads = 1, MaxWaitingReads = 0, ReadTimeout = TimeSpan.FromSeconds(60) });
        Assert.AreEqual(AuditReadStatus.Cancelled, await StatusAsync(reader, caller.Token));

        EfAuditReader<AuditTestContext> hasty = ReadHost.Reader(factory, new EfAuditReaderOptions { MaxConcurrentReads = 1, MaxWaitingReads = 0, ReadTimeout = TimeSpan.FromMilliseconds(50) });
        gate.OnOpening = null;
        using CancellationTokenSource other = new();
        Assert.AreEqual(AuditReadStatus.Timeout, await StatusAsync(hasty, other.Token));
        AuditEventPage validated = await hasty.ReadEventAsync("tenant-a", "evt-000000", Token);
        Assert.AreEqual(AuditReadStatus.Timeout, validated.Status);

        // The one slot of each reader is free again.
        gate.Held = false;
        Assert.AreEqual(AuditReadStatus.Success, await StatusAsync(reader, Token));
        Assert.AreEqual(0, hasty.InFlightReads);
    }

    // A misconfiguration throws while the read holds its running slot. With one slot, a slot kept would leave the next read waiting until
    // its timeout.
    [TestMethod]
    [Timeout(60_000)]
    public async Task AReadThatThrowsForAMisconfiguration_GivesItsRunningSlotBack()
    {
        await using SqliteReadHost host = await SeededAsync(Token);
        TestContextFactory factory = host.NewFactory();
        EfAuditReader<AuditTestContext> reader = ReadHost.Reader(factory, new EfAuditReaderOptions { MaxConcurrentReads = 1, MaxWaitingReads = 0, ReadTimeout = TimeSpan.FromSeconds(20) });
        factory.OnCreated = context => context.Database.BeginTransaction();

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await reader.ReadRowAsync("tenant-a", "evt-000000", Token));
        factory.OnCreated = null;

        Assert.AreEqual(AuditReadStatus.Success, await StatusAsync(reader, Token));
        Assert.AreEqual(0, reader.InFlightReads);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AFactoryOrQueryThatFails_IsStorageUnavailable_ForEveryPath_AndLeavesTheReaderUsable()
    {
        await using SqliteReadHost host = await SeededAsync(Token);
        TestContextFactory factory = host.NewFactory();
        EfAuditReader<AuditTestContext> reader = ReadHost.Reader(factory, new EfAuditReaderOptions { MaxConcurrentReads = 1, MaxWaitingReads = 0 });

        factory.FailCreate = _ => new InvalidOperationException("injected");
        Assert.AreEqual(AuditReadStatus.StorageUnavailable, await StatusAsync(reader, Token));
        factory.FailCreate = null;
        Assert.AreEqual(AuditReadStatus.Success, await StatusAsync(reader, Token));

        // The table is gone: the command fails in the provider, on the raw and the compiled paths.
        await host.ExecuteAsync("ALTER TABLE web3_audit_events RENAME TO elsewhere", Token);
        using (AuditRowPage rows = await reader.ReadRowsByTimeAsync("tenant-a", From, To, cancellationToken: Token))
        {
            Assert.AreEqual(AuditReadStatus.StorageUnavailable, rows.Status);
            Assert.AreEqual(0, rows.Count);
        }

        Assert.AreEqual(AuditReadStatus.StorageUnavailable, (await reader.ReadEventAsync("tenant-a", "evt-000000", Token)).Status);
        Assert.AreEqual(AuditReadStatus.StorageUnavailable, (await reader.ReadEventsByOperationAsync("tenant-a", "op-1", cancellationToken: Token)).Status);
        await host.ExecuteAsync("ALTER TABLE elsewhere RENAME TO web3_audit_events", Token);
        Assert.AreEqual(AuditReadStatus.Success, await StatusAsync(reader, Token));
    }

    // The same exception types that a damaged value raises say nothing about a row when the factory, the connection or a host's
    // interceptor throws them: that would be a false alarm of tampering.
    [TestMethod]
    [Timeout(60_000)]
    public async Task AFailureThatIsNotAStoredValue_IsNeverCalledCorrupt_WhateverItsType()
    {
        await using SqliteReadHost host = await SeededAsync(Token);
        foreach (Exception fault in new Exception[] { new InvalidCastException(), new FormatException(), new OverflowException(), new InvalidOperationException("injected") })
        {
            string name = fault.GetType().Name;
            TestContextFactory factory = host.NewFactory();
            factory.FailCreate = _ => fault;
            await AssertUnavailableAsync(ReadHost.Reader(factory), name + " from the factory");
            await AssertUnavailableAsync(ReadHost.Reader(host.NewFactory(b => b.AddInterceptors(new OpenGate { Held = false, Fault = fault }))), name + " on opening");

            // The command itself: the reader's own, which only the connection sees.
            using RecordingSqliteConnection connection = new(host.ConnectionString) { OnExecuting = _ => throw fault };
            await AssertUnavailableAsync(ReadHost.Reader(new TestContextFactory(b => b.UseSqlite(connection))), name + " from the command");
        }

        async Task AssertUnavailableAsync(EfAuditReader<AuditTestContext> reader, string what)
        {
            Assert.AreEqual(AuditReadStatus.StorageUnavailable, await StatusAsync(reader, Token), what);
            Assert.AreEqual(AuditReadStatus.StorageUnavailable, (await reader.ReadEventAsync("tenant-a", "evt-000000", Token)).Status, what);
        }
    }

    // ---- what the reader sends ----

    [TestMethod]
    [Timeout(60_000)]
    public async Task EveryRawCommand_IsTheModelsFixedText_WithEveryValueAsAParameter_AndOneRowMoreThanThePage()
    {
        await using SqliteReadHost host = await SeededAsync(Token);
        using RecordingSqliteConnection connection = new(host.ConnectionString);
        TestContextFactory factory = new(b => b.UseSqlite(connection));
        EfAuditReader<AuditTestContext> reader = ReadHost.Reader(factory, new EfAuditReaderOptions { ReadTimeout = TimeSpan.FromMilliseconds(6500) });
        const string Scope = "canary-scope-7f3a";
        const string Id = "canary-id-7f3a";
        await host.SeedAsync(Enumerable.Range(0, 3).Select(i => ReadEvents.Decision(Scope, ReadEvents.Id(i), at: i, operationId: Id, item: i)), Token);

        using AuditRowPage point = await reader.ReadRowAsync(Scope, Id, Token);
        AuditEventPage pointEvent = await reader.ReadEventAsync(Scope, Id, Token);
        Assert.IsEmpty(pointEvent.Events);
        using AuditRowPage first = await reader.ReadRowsByOperationAsync(Scope, Id, pageSize: 1, cancellationToken: Token);
        using AuditRowPage after = await reader.ReadRowsByOperationAsync(Scope, Id, pageSize: 1, cursor: first.NextCursor, cancellationToken: Token);
        using AuditRowPage time = await reader.ReadRowsByTimeAsync(Scope, From, To, 7, cancellationToken: Token);
        // The range starts well before the first row, so that a lower bound raised to the cursor's time can be told from the range's.
        DateTimeOffset early = ReadEvents.At(-500);
        AuditEventPage timeFirst = await reader.ReadEventsByTimeAsync(Scope, early, To, 2, cancellationToken: Token);
        AuditEventPage timeAfter = await reader.ReadEventsByTimeAsync(Scope, early, To, 2, timeFirst.NextCursor, Token);

        Assert.HasCount(1, timeAfter.Events);
        using (AuditTestContext context = host.NewFactory().CreateDbContext())
        {
            AuditReadPlan plan = AuditReadPlan.Create(context);
            (AuditQueryShape Shape, bool Record, int Limit, int Parameters)[] expected =
            [
                (AuditQueryShape.Point, false, 1, 2), (AuditQueryShape.Point, true, 1, 2), (AuditQueryShape.OperationFirst, false, 2, 5), (AuditQueryShape.OperationAfter, false, 2, 6),
                (AuditQueryShape.TimeFirst, false, 8, 4), (AuditQueryShape.TimeFirst, true, 3, 4), (AuditQueryShape.TimeAfter, true, 3, 6),
            ];
            Assert.HasCount(expected.Length, connection.Ran);
            foreach (((AuditQueryShape shape, bool record, int limit, int parameters), RanCommand ran) in expected.Zip(connection.Ran))
            {
                Assert.AreEqual(plan.Statement(shape, record).Text, ran.Text);
                Assert.DoesNotContain("canary", ran.Text);
                Assert.AreEqual(
                    limit,
                    shape == AuditQueryShape.Point ? 1 : Convert.ToInt32(ran.Parameters["@limit"], System.Globalization.CultureInfo.InvariantCulture),
                    shape.ToString());
                Assert.HasCount(parameters, ran.Parameters, shape.ToString());
                Assert.AreEqual(Scope, ran.Parameters["@scope"]);
                Assert.AreEqual(7, ran.TimeoutSeconds, "the read timeout, rounded up to whole seconds");
                Assert.AreEqual(record, ran.Text.Contains("\"record\"", StringComparison.Ordinal), "only a validated read selects the record");
            }

            // A continuation starts its range at the last row's time, which SQLite seeks by.
            long second = ReadEvents.At(1).ToUnixTimeMilliseconds();
            Assert.AreEqual(second, connection.Ran[^1].Parameters["@from"]);
            Assert.AreEqual(second, connection.Ran[^1].Parameters["@after"]);
            Assert.AreEqual(early.ToUnixTimeMilliseconds(), connection.Ran[^2].Parameters["@from"], "a first page starts at the range");
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheCommandTextBuilder_UsesOnlyTheNamesItIsGiven_AndTheParametersOfItsShape()
    {
        AuditTableNames names = new("[t]", [.. Enumerable.Range(0, 15).Select(i => "[c" + i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture) + "]")]);
        Dictionary<AuditQueryShape, string[]> parameters = new()
        {
            [AuditQueryShape.Point] = ["@event", "@scope"],
            [AuditQueryShape.OperationFirst] = ["@limit", "@max", "@min", "@operation", "@scope"],
            [AuditQueryShape.OperationAfter] = ["@after", "@afterId", "@limit", "@max", "@operation", "@scope"],
            [AuditQueryShape.TimeFirst] = ["@from", "@limit", "@scope", "@to"],
            [AuditQueryShape.TimeAfter] = ["@after", "@afterId", "@from", "@limit", "@scope", "@to"],
        };

        // What each provider's select list takes: SQLite bounds every text column by its length in bytes, PostgreSQL the record only.
        static string Text(int column, int limit) => $"CASE WHEN length(CAST([c{column:D2}] AS BLOB)) > {2 * limit} THEN x'' ELSE [c{column:D2}] END";
        string[] sqlite =
        [
            Text(0, 64), Text(1, 64), Text(2, 64), Text(3, 64), "[c04]", Text(5, 64), Text(6, 16), "[c07]", Text(8, 64), Text(9, 16), Text(10, 16),
            "[c11]", Text(12, 16), "[c13]", Text(14, 4096),
        ];
        string[] postgres = [.. names.Columns.Select((c, i) => (i == 14 ? "substring([c14] FROM 1 FOR 4097)" : c) + " AS " + (char)('a' + i))];

        foreach ((AuditQueryShape shape, string[] expected) in parameters)
        {
            foreach (bool record in new[] { false, true })
            {
                AuditStatement named = AuditReadPlan.Build(shape, record, names, postgres: false);
                AuditStatement numbered = AuditReadPlan.Build(shape, record, names, postgres: true);
                int columns = record ? 15 : 14;

                Assert.IsTrue(named.Text.StartsWith("SELECT " + string.Join(", ", sqlite.Take(columns)) + " FROM [t] WHERE [c00] = ", StringComparison.Ordinal), named.Text);
                Assert.IsTrue(numbered.Text.StartsWith("SELECT " + string.Join(", ", postgres.Take(columns)) + " FROM [t] WHERE [c00] = ", StringComparison.Ordinal), numbered.Text);
                foreach (AuditStatement statement in new[] { named, numbered })
                {
                    CollectionAssert.AreEqual(expected, statement.Parameters.Order(StringComparer.Ordinal).ToArray(), shape.ToString());
                    Assert.DoesNotContain("'", statement.Text.Replace("x''", string.Empty, StringComparison.Ordinal));
                }

                // After the select list the two differ in the placeholders only, and the n-th positional one is the n-th parameter.
                static string Tail(string text) => text[text.IndexOf(" FROM [t] WHERE ", StringComparison.Ordinal)..];
                string back = System.Text.RegularExpressions.Regex.Replace(
                    Tail(numbered.Text), "\\$([0-9]+)", m => numbered.Parameters[int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) - 1]);
                Assert.AreEqual(Tail(named.Text), back);
                CollectionAssert.AreEqual(expected, System.Text.RegularExpressions.Regex.Matches(named.Text, "@[A-Za-z]+").Select(m => m.Value).Order(StringComparer.Ordinal).ToArray());
                Assert.DoesNotContain("@", numbered.Text);
                Assert.IsTrue(named.Text.EndsWith(shape == AuditQueryShape.Point ? " LIMIT 1" : " LIMIT @limit", StringComparison.Ordinal), named.Text);
                Assert.AreEqual(shape != AuditQueryShape.Point, named.Text.Contains("ORDER BY [t].[c", StringComparison.Ordinal), "ordered by the table's columns, named in full");
            }
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task NoReadTracksAnEntity()
    {
        await using SqliteReadHost host = await SeededAsync(Token);
        TestContextFactory factory = host.NewFactory();
        int tracked = 0;
        factory.OnCreated = context => context.ChangeTracker.Tracked += (_, _) => tracked++;
        EfAuditReader<AuditTestContext> reader = ReadHost.Reader(factory);

        using AuditRowPage rows = await reader.ReadRowsByTimeAsync("tenant-a", From, To, cancellationToken: Token);
        AuditEventPage point = await reader.ReadEventAsync("tenant-a", "evt-000000", Token);
        AuditEventPage page = await reader.ReadEventsByOperationAsync("tenant-a", "op-1", cancellationToken: Token);

        Assert.AreEqual((3, 1, 3), (rows.Count, point.Events.Length, page.Events.Length));
        Assert.AreEqual(0, tracked);
    }

    // A pooled context keeps its count of openings, so an unmatched one would hold a connection after later queries. The command
    // timeout the point lookup sets and anything tracked must not reach the next user either.
    [TestMethod]
    [Timeout(60_000)]
    public async Task APooledContextTheReaderUsed_KeepsNothingForItsNextUser()
    {
        await using SqliteReadHost host = await SeededAsync(Token);
        Microsoft.EntityFrameworkCore.Infrastructure.PooledDbContextFactory<AuditTestContext> pooled = new(
            new DbContextOptionsBuilder<AuditTestContext>().UseSqlite(host.ConnectionString).Options, poolSize: 1);
        EfAuditReader<AuditTestContext> reader = ReadHost.Reader(pooled);
        AuditTestContext lent = await pooled.CreateDbContextAsync(Token);
        await lent.DisposeAsync();
        using (AuditRowPage rows = await reader.ReadRowsByTimeAsync("tenant-a", From, To, cancellationToken: Token))
        {
            Assert.AreEqual(3, rows.Count);
        }

        await reader.ReadEventAsync("tenant-a", "evt-000000", Token);
        await using AuditTestContext context = await pooled.CreateDbContextAsync(Token);
        Assert.AreSame(lent, context, "the pool of one handed out the context the reads used");
        Assert.IsNull(context.Database.GetCommandTimeout());
        Assert.IsEmpty(context.ChangeTracker.Entries());
        await context.Set<Web3AuditRecord>().CountAsync(Token);

        Assert.AreEqual(System.Data.ConnectionState.Closed, context.Database.GetDbConnection().State);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AContextThatFailsToDispose_DoesNotChangeTheReadOrEscape()
    {
        await using SqliteReadHost host = await SeededAsync(Token);
        EfAuditReader<AuditTestContext> reader = ReadHost.Reader(host.NewFactory(b => b.AddInterceptors(new FailingClose())));

        using AuditRowPage rows = await reader.ReadRowsByTimeAsync("tenant-a", From, To, cancellationToken: Token);

        Assert.AreEqual((AuditReadStatus.Success, 3), (rows.Status, rows.Count));
    }

    private sealed class FailingClose : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionClosingAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result) =>
            throw new InvalidOperationException("injected close failure");
    }

    // A factory may hand out contexts with different models, and the writer's compiled query works with the first model it meets.
    [TestMethod]
    [Timeout(60_000)]
    public async Task ContextsWithDifferentModels_AreEachReadAndResolvedWithTheirOwn()
    {
        await using SqliteReadHost host = await SeededAsync(Token);
        int created = 0;
        Func<bool> alternate = () => Interlocked.Increment(ref created) % 2 == 0;
        TestContextFactory factory = new(builder =>
        {
            builder.UseSqlite(host.ConnectionString);
            if (alternate())
            {
                builder.ReplaceService<IModelCustomizer, ExtraIndexCustomizer>();
            }
        });
        EfAuditReader<AuditTestContext> reader = ReadHost.Reader(factory);
        HashSet<object> models = [];
        factory.OnCreated = context => models.Add(context.Model);

        for (int i = 0; i < 4; i++)
        {
            Assert.AreEqual(AuditReadStatus.Success, (await reader.ReadEventAsync("tenant-a", "evt-000000", Token)).Status, $"read {i}");
            using AuditRowPage rows = await reader.ReadRowsByTimeAsync("tenant-a", From, To, cancellationToken: Token);
            Assert.AreEqual(3, rows.Count);
        }

        Assert.HasCount(2, models, "the factory did alternate between two models");

        // The writer's resolution read, on each model in turn: a retry is recognised only if the read runs.
        EfAuditWriter<AuditTestContext> writer = new(factory, new EfAuditWriterOptions());
        Web3AuditEvent entry = ReadEvents.Decision("tenant-a", "evt-retry");
        Assert.AreEqual(AuditReceiptReason.Retained, (await writer.WriteAsync(entry, Token)).Reason);
        for (int i = 0; i < 4; i++)
        {
            Assert.AreEqual(AuditReceiptReason.DuplicateRetry, (await writer.WriteAsync(entry, Token)).Reason, $"retry {i}");

            // A retry makes two contexts, the save's and the read's: one more, so the next read gets the other model.
            await factory.CreateDbContext().DisposeAsync();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ConcurrentReads_OfManyScopes_EachHoldOnlyTheirOwnRows()
    {
        await using SqliteReadHost host = new();
        const int Readers = 32;
        await host.SeedAsync(
            Enumerable.Range(0, Readers).SelectMany(s => Enumerable.Range(0, 20).Select(i => ReadEvents.Decision("scope-" + s, "s" + s + "-" + i, at: i))),
            Token);
        EfAuditReader<AuditTestContext> reader = host.Reader(new EfAuditReaderOptions { MaxConcurrentReads = Readers, ReadTimeout = TimeSpan.FromSeconds(60) });

        // A thread for each reader, and a barrier that every reader reaches while it holds its page: in every round all the pages
        // are live at once before any of them is looked at.
        using Barrier allHoldAPage = new(Readers);
        ConcurrentQueue<Exception> failures = new();
        Thread[] threads = [.. Enumerable.Range(0, Readers).Select(s => new Thread(() =>
        {
            try
            {
                for (int round = 0; round < 25; round++)
                {
                    using AuditRowPage rows = reader.ReadRowsByTimeAsync("scope-" + s, From, To, cancellationToken: Token).AsTask().GetAwaiter().GetResult();
                    Assert.IsTrue(allHoldAPage.SignalAndWait(TimeSpan.FromSeconds(30), Token), "a reader did not reach the barrier");
                    Assert.AreEqual(20, rows.Count);
                    for (int i = 0; i < rows.Count; i++)
                    {
                        Assert.AreEqual("s" + s + "-" + i, rows[i].GetEventId());
                        Assert.AreEqual("scope-" + s, rows[i].Scope);
                    }
                }
            }
            catch (Exception ex)
            {
                failures.Enqueue(ex);

                // The others go on without this reader, instead of waiting for it.
                allHoldAPage.RemoveParticipant();
            }
        }) { IsBackground = true })];

        foreach (Thread thread in threads)
        {
            thread.Start();
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        Assert.IsEmpty(failures, failures.TryPeek(out Exception? first) ? first.ToString() : "");
    }
}
