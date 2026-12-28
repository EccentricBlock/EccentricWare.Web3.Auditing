using EccentricWare.Web3.Auditing.EntityFrameworkCore;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// Several writers on one PostgreSQL database, on the durable fixture: the primary key admits one row per key whatever the writers do at
/// once, and every other writer of that key learns from the resolution read what it met.
/// </summary>
[TestClass]
[TestCategory(PostgresFixture.Category)]
public sealed class EfAuditWriterPostgresConcurrencyTests
{
    private Task<PostgresScope> ScopeAsync(int maxPoolSize = 20) => PostgresFixture.Durable.ScopeAsync(GetType(), TestContext!.CancellationToken, maxPoolSize);

    // Holds each INSERT until as many have arrived as there are writers, so they meet in the database.
    private static Func<string, CancellationToken, Task> Together(int writers)
    {
        TaskCompletionSource all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int arrived = 0;
        return (text, token) =>
        {
            if (!text.StartsWith("INSERT", StringComparison.Ordinal))
            {
                return Task.CompletedTask;
            }

            if (Interlocked.Increment(ref arrived) == writers)
            {
                all.SetResult();
            }

            return all.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
        };
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow(false, false, AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry)]
    [DataRow(false, true, AuditReceiptStatus.Failed, AuditReceiptReason.Conflict)]
    [DataRow(true, false, AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry)]
    [DataRow(true, true, AuditReceiptStatus.Failed, AuditReceiptReason.Conflict)]
    public async Task TwoWritersOfOneKeyAtOnce_StoreOneRow_AndTheOtherLearnsWhatItMet(bool strict, bool differentRecords, AuditReceiptStatus otherStatus, AuditReceiptReason otherReason)
    {
        await using PostgresScope pg = await ScopeAsync();
        CommandScript script = new() { OnExecuting = Together(2) };
        EfAuditWriter<AuditTestContext>[] writers = [.. Enumerable.Range(0, 2).Select(_ => new EfAuditWriter<AuditTestContext>(pg.NewFactory(b => b.AddInterceptors(script)), new EfAuditWriterOptions { StrictDurabilityCheck = strict }))];
        Web3AuditEvent first = pg.Event(1);
        Web3AuditEvent second = differentRecords ? (EventSpec.Decision() with { Scope = pg.Scope, EventId = first.EventId, FindingCodes = ["X"] }).Build() : first;
        Web3AuditEvent[] events = [first, second];

        AuditReceipt[] receipts = await Task.WhenAll(events.Select((e, i) => writers[i].WriteAsync(e, CancellationToken.None).AsTask()));

        Assert.AreEqual((2, 1), (script.Inserts, script.Selects), "both inserted, and one met the key");
        int winner = Array.FindIndex(receipts, r => r.Reason == AuditReceiptReason.Retained);
        Assert.AreEqual(strict ? AuditReceiptStatus.Committed : AuditReceiptStatus.Accepted, receipts[winner].Status);
        Assert.AreEqual((otherStatus, otherReason), (receipts[1 - winner].Status, receipts[1 - winner].Reason));
        Assert.AreEqual(ReferenceEncoder.Encode(events[winner]), Assert.ContainsSingle(await pg.RecordsAsync(TestContext!.CancellationToken)).Value);
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public Task ConcurrentWritersOfTheSameKeys_StoreEachKeyOnce_AndExplainEveryReceipt() => WriteTheSameKeysFromFourWritersAsync(keys: 100);

    [TestMethod]
    [TestCategory(PostgresFixture.HeavyCategory)]
    [Timeout(900_000)]
    public Task UnderSustainedLoad_ConcurrentWritersStoreEachKeyOnce_AndExplainEveryReceipt()
    {
        PostgresFixture.RequireHeavy();
        return WriteTheSameKeysFromFourWritersAsync(keys: 25_000);
    }

    // Four writers write every key, 32 calls at a time. One key in ten is written by the last writer with a different record.
    private async Task WriteTheSameKeysFromFourWritersAsync(int keys)
    {
        const int Writers = 4;
        CancellationToken ct = TestContext!.CancellationToken;
        await using PostgresScope pg = await ScopeAsync(maxPoolSize: 40);
        TestContextFactory factory = pg.NewFactory();
        EfAuditWriter<AuditTestContext>[] writers =
        [
            .. Enumerable.Range(0, Writers).Select(_ => new EfAuditWriter<AuditTestContext>(factory, new EfAuditWriterOptions { MaxConcurrentWrites = 8, MaxWaitingWrites = 64, CommandTimeout = TimeSpan.FromSeconds(60), ResolutionTimeout = TimeSpan.FromSeconds(60) })),
        ];
        Web3AuditEvent Write(int key, int writer) => writer == Writers - 1 && key % 10 == 0
            ? (EventSpec.Decision() with { Scope = pg.Scope, EventId = $"evt-{key:D8}", FindingCodes = ["X"] }).Build()
            : pg.Event(key);
        AuditReceipt[][] receipts = [.. Enumerable.Range(0, keys).Select(_ => new AuditReceipt[Writers])];

        await Parallel.ForEachAsync(
            Enumerable.Range(0, keys * Writers),
            new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = ct },
            async (call, _) =>
            {
                int key = call / Writers, writer = call % Writers;
                receipts[key][writer] = await writers[writer].WriteAsync(Write(key, writer), CancellationToken.None);
            });

        Dictionary<string, string> stored = await pg.RecordsAsync(ct);
        Assert.HasCount(keys, stored);
        for (int key = 0; key < keys; key++)
        {
            string record = stored[$"evt-{key:D8}"];
            Assert.ContainsSingle(receipts[key].Where(r => r.Reason == AuditReceiptReason.Retained), $"key {key}");
            for (int writer = 0; writer < Writers; writer++)
            {
                AuditReceipt receipt = receipts[key][writer];
                bool same = ReferenceEncoder.Encode(Write(key, writer)) == record;
                if (receipt.Reason == AuditReceiptReason.Retained)
                {
                    Assert.IsTrue(same, $"key {key}: the stored record is not the retained writer's");
                }

                Assert.AreEqual(
                    same ? (AuditReceiptStatus.Accepted, receipt.Reason == AuditReceiptReason.Retained ? AuditReceiptReason.Retained : AuditReceiptReason.DuplicateRetry) : (AuditReceiptStatus.Failed, AuditReceiptReason.Conflict),
                    (receipt.Status, receipt.Reason),
                    $"key {key}, writer {writer}");
            }
        }

        Assert.IsTrue(Array.TrueForAll(writers, w => w.InFlightWrites == 0));
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task AWriteWaitingInTheServer_DoesNotHoldTheCallingThread_AndTheNextIsSaturated()
    {
        CancellationToken ct = TestContext!.CancellationToken;
        await using PostgresScope pg = await ScopeAsync();
        TestContextFactory factory = pg.NewFactory();
        EfAuditWriter<AuditTestContext> writer = new(factory, new EfAuditWriterOptions { MaxWaitingWrites = 0, CommandTimeout = TimeSpan.FromSeconds(60) });
        Task<AuditReceipt> waiting;
        await using (await pg.LockTableAsync("EXCLUSIVE", ct))
        {
            // The call returns while the server still holds the statement: unlike SQLite, this provider is asynchronous.
            waiting = writer.WriteAsync(pg.Event(1), CancellationToken.None).AsTask();
            await pg.WaitForABlockedBackendAsync(waiting, ct);

            AuditReceipt refused = await writer.WriteAsync(pg.Event(2), CancellationToken.None);

            Assert.IsFalse(waiting.IsCompleted);
            Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Saturated), (refused.Status, refused.Reason));
            Assert.AreEqual(1, factory.Creates, "the refused write built nothing");
        }

        AuditReceipt receipt = await waiting;
        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason));
        Assert.AreEqual(AuditReceiptReason.Retained, (await writer.WriteAsync(pg.Event(2), CancellationToken.None)).Reason, "the slot was returned");
    }

    public TestContext? TestContext { get; set; }
}
