using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// A failure of the host's code in <c>OnConfiguring</c> or <c>OnModelCreating</c>. EF Core runs both at the first use of a context,
/// which is the writer's or the reader's, and not in the factory. A failure there is a receipt or a status, as a factory's is, except
/// <see cref="InvalidOperationException"/>, which is how a misconfiguration shows, and <see cref="MissingMemberException"/>, which is
/// how trimming can show: both stay loud.
/// </summary>
[TestClass]
public sealed class EfFirstUseFailureTests
{
    // Every context builds its model anew, so OnModelCreating runs for each one and no other test's model is used.
    private sealed class HostContext(string connectionString, Factory host) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            host.Configuring?.Invoke();
            optionsBuilder.UseSqlite(connectionString).EnableServiceProviderCaching(false);
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            host.CreatingModel?.Invoke();
            modelBuilder.AddWeb3Auditing();
        }
    }

    private sealed class Factory(string connectionString) : IDbContextFactory<HostContext>
    {
        private int _creates;

        public Action? Configuring { get; private set; }

        public Action? CreatingModel { get; private set; }

        public int Creates => Volatile.Read(ref _creates);

        public void Fail(bool inModelCreating, Action? failure) => (Configuring, CreatingModel) = inModelCreating ? (null, failure) : (failure, (Action?)null);

        public HostContext CreateDbContext()
        {
            Interlocked.Increment(ref _creates);
            return new HostContext(connectionString, this);
        }
    }

    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    [Timeout(60_000)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AHostFailureAtTheWritersFirstUse_IsStorageUnavailableAndWarnedAbout_WithNothingStored_AndTheWriterRecovers(bool inModelCreating)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        Factory factory = new(file.ConnectionString);
        factory.Fail(inModelCreating, () => throw new TimeoutException("the secret store is unavailable"));
        CapturingLogger log = new();
        EfAuditWriter<HostContext> writer = new(factory, new EfAuditWriterOptions { Logger = log, MaxConcurrentWrites = 1, MaxWaitingWrites = 0 });

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), Token);

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable), (receipt.Status, receipt.Reason));
        Assert.AreEqual(1, factory.Creates, "nothing was dispatched, so there is nothing to resolve");
        Assert.AreEqual(0, writer.InFlightWrites);
        Assert.AreEqual(0, file.RowCount());
        Assert.AreEqual(2103, Assert.ContainsSingle(log.Entries).Id.Id);

        factory.Fail(inModelCreating, null);
        Assert.AreEqual(AuditReceiptStatus.Committed, (await writer.WriteAsync(TestEvents.Numbered(1), Token)).Status);
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AHostFailureAtTheReadersFirstUse_IsStorageUnavailableAndWarnedAbout_AndTheReaderRecovers(bool inModelCreating)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        Factory factory = new(file.ConnectionString);
        factory.Fail(inModelCreating, () => throw new TimeoutException("the secret store is unavailable"));
        CapturingLogger log = new();
        EfAuditReader<HostContext> reader = new(factory, new EfAuditReaderOptions { Logger = log, MaxConcurrentReads = 1, MaxWaitingReads = 0 });

        using (AuditRowPage page = await reader.ReadRowAsync("tenant-a", "evt-1", Token))
        {
            Assert.AreEqual(AuditReadStatus.StorageUnavailable, page.Status);
            Assert.AreEqual(0, page.Count);
        }

        Assert.AreEqual(0, reader.InFlightReads);
        Assert.AreEqual(3000, Assert.ContainsSingle(log.Entries).Id.Id);

        factory.Fail(inModelCreating, null);
        using AuditRowPage recovered = await reader.ReadRowAsync("tenant-a", "evt-1", Token);
        Assert.AreEqual(AuditReadStatus.Success, recovered.Status);
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AHostFailureAtFirstUse_ThatComesWithTheCallersCancellation_IsCancelled(bool inModelCreating)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        Factory factory = new(file.ConnectionString);
        EfAuditWriter<HostContext> writer = new(factory, new EfAuditWriterOptions());
        EfAuditReader<HostContext> reader = new(factory, new EfAuditReaderOptions());

        using CancellationTokenSource write = new();
        factory.Fail(inModelCreating, () => CancelAndThrow(write));
        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), write.Token);

        using CancellationTokenSource read = new();
        factory.Fail(inModelCreating, () => CancelAndThrow(read));
        using AuditRowPage page = await reader.ReadRowAsync("tenant-a", "evt-1", read.Token);

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled), (receipt.Status, receipt.Reason));
        Assert.AreEqual(AuditReadStatus.Cancelled, page.Status);

        static void CancelAndThrow(CancellationTokenSource source)
        {
            source.Cancel();
            source.Token.ThrowIfCancellationRequested();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AnInvalidOperationAtFirstUse_IsAMisconfiguration_AndStillThrows(bool inModelCreating)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        Factory factory = new(file.ConnectionString);
        factory.Fail(inModelCreating, () => throw new InvalidOperationException("misconfigured"));
        EfAuditWriter<HostContext> writer = new(factory, new EfAuditWriterOptions());
        EfAuditReader<HostContext> reader = new(factory, new EfAuditReaderOptions());

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => writer.WriteAsync(TestEvents.Numbered(1), Token).AsTask());
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await reader.ReadRowAsync("tenant-a", "evt-1", Token));

        Assert.AreEqual(0, writer.InFlightWrites);
        Assert.AreEqual(0, reader.InFlightReads);
        Assert.AreEqual(0, file.RowCount());
    }

    // What a trimmed application with no compiled model gets from EF Core. It is a fault of the build, which no retry mends.
    [TestMethod]
    [Timeout(60_000)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AMissingMemberAtFirstUse_AsATrimmedApplicationCanRaise_StillThrows(bool inModelCreating)
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        Factory factory = new(file.ConnectionString);
        factory.Fail(inModelCreating, () => throw new MissingMethodException("trimmed away"));
        EfAuditWriter<HostContext> writer = new(factory, new EfAuditWriterOptions());
        EfAuditReader<HostContext> reader = new(factory, new EfAuditReaderOptions());

        await Assert.ThrowsExactlyAsync<MissingMethodException>(() => writer.WriteAsync(TestEvents.Numbered(1), Token).AsTask());
        await Assert.ThrowsExactlyAsync<MissingMethodException>(async () => await reader.ReadRowAsync("tenant-a", "evt-1", Token));

        Assert.AreEqual(0, writer.InFlightWrites);
        Assert.AreEqual(0, reader.InFlightReads);
        Assert.AreEqual(0, file.RowCount());
    }
}
