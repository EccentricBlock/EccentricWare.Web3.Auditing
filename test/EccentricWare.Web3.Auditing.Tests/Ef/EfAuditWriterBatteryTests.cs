using EccentricWare.Web3.Auditing.EntityFrameworkCore;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// The shared outcome battery against the EF writer. The registry's <c>only-durable-writers-commit</c> test skips a
/// <c>Durable</c> writer, so this file proves the EF-specific half: COMMITTED appears only when durability is verified, and the same
/// ten outcomes are coherent and bound to the writer in every configuration.
/// </summary>
[TestClass]
public sealed class EfAuditWriterBatteryTests
{
    private static EfAuditWriter<AuditTestContext> Writer(TestContextFactory factory, bool assertDurableCommit = false) =>
        EfAuditWriterReceiptTests.NewWriter(factory, new EfAuditWriterOptions { MaxEventBytes = OutcomeBattery.RecommendedMaxEventBytes, AssertDurableCommit = assertDurableCommit });

    [TestMethod]
    [Timeout(60_000)]
    public async Task OnAVerifiedDurableFile_TheBatteryProducesTheExpectedReceipts_AndCommitsEveryStoredOutcome()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = Writer(file.NewFactory());

        IReadOnlyList<BatteryStep> steps = await OutcomeBattery.RunAsync(writer);

        CollectionAssert.AreEqual(
            new[]
            {
                (AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry),
                (AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry), (AuditReceiptStatus.Failed, AuditReceiptReason.Conflict),
                (AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (AuditReceiptStatus.Committed, AuditReceiptReason.Retained),
                (AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled),
                (AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled), (AuditReceiptStatus.Failed, AuditReceiptReason.EventTooLarge),
            },
            steps.Select(s => (s.Receipt.Status, s.Receipt.Reason)).ToArray());
        foreach (BatteryStep step in steps)
        {
            Assert.AreEqual(writer.WriterId, step.Receipt.WriterId, step.Name);
            Assert.AreEqual(step.Receipt.Status == AuditReceiptStatus.Committed, step.Receipt.IsCommittedFor(writer.WriterId, step.Event), step.Name);
            _ = new AuditReceipt(step.Receipt.Status, step.Receipt.Reason, step.Receipt.WriterId, step.Event);
        }

        Assert.AreEqual(4, file.RowCount(), "four distinct events were stored; the conflict, the cancelled and the oversized were not");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task WhenDurabilityIsNotVerified_TheBatteryNeverReturnsCommitted_ForSynchronousOffNormalAndAnotherProvider()
    {
        foreach (Action<Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<AuditTestContext>> configure in new Action<Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<AuditTestContext>>[]
        {
            b => b.AddInterceptors(new PragmaInterceptor("synchronous=OFF")),
            b => b.AddInterceptors(new PragmaInterceptor("synchronous=NORMAL")),
            b => b.ReplaceService<Microsoft.EntityFrameworkCore.Storage.IDatabaseProvider, RenamedProvider>(),
        })
        {
            using SqliteFile file = new SqliteFile().CreateSchema();
            EfAuditWriter<AuditTestContext> writer = Writer(file.NewFactory(configure));

            await OutcomeBattery.AssertNeverCommittedAsync(writer);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task OnAnInMemoryDatabase_TheBatteryNeverReturnsCommitted()
    {
        using Microsoft.Data.Sqlite.SqliteConnection keeper = new("Data Source=:memory:");
        keeper.Open();
        TestContextFactory factory = new(b => Microsoft.EntityFrameworkCore.SqliteDbContextOptionsBuilderExtensions.UseSqlite(b, keeper));
        using (AuditTestContext setup = factory.CreateDbContext())
        {
            setup.Database.EnsureCreated();
        }

        await OutcomeBattery.AssertNeverCommittedAsync(Writer(factory, assertDurableCommit: true));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheBattery_IsNotVacuousForTheEfWriter_BecauseTheAssertionChangesTheOutcomeOnAnotherProvider()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        Action<Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<AuditTestContext>> notSqlite = b => b.ReplaceService<Microsoft.EntityFrameworkCore.Storage.IDatabaseProvider, RenamedProvider>();
        EfAuditWriter<AuditTestContext> asserted = Writer(file.NewFactory(notSqlite), assertDurableCommit: true);

        IReadOnlyList<BatteryStep> steps = await OutcomeBattery.RunAsync(asserted);

        Assert.IsTrue(steps.Any(s => s.Receipt.Status == AuditReceiptStatus.Committed), "with the host's assertion the same battery does commit");
        await Assert.ThrowsExactlyAsync<AssertFailedException>(() => OutcomeBattery.AssertNeverCommittedAsync(Writer(new SqliteFile().CreateSchema().NewFactory(notSqlite), assertDurableCommit: true)));
    }
}
