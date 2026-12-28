using System.Data.Common;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>A host context whose disposal fails after it has released its connection, as a faulty pooled or wrapped context might.</summary>
internal sealed class DisposeFaultContext(DbContextOptions<DisposeFaultContext> options, DisposeFaultFactory owner) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.AddWeb3Auditing();
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (owner.Faulting)
        {
            owner.RecordFault();
            throw new InvalidOperationException("the context failed to dispose");
        }
    }
}

/// <summary>A factory over a SQLite file whose contexts throw from <c>DisposeAsync</c> while <see cref="Faulting"/> is set.</summary>
internal sealed class DisposeFaultFactory(string connectionString) : IDbContextFactory<DisposeFaultContext>
{
    private int _faults;

    public bool Faulting { get; set; }

    /// <summary>How many disposals threw.</summary>
    public int Faults => Volatile.Read(ref _faults);

    public void RecordFault() => Interlocked.Increment(ref _faults);

    public DisposeFaultContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<DisposeFaultContext>().UseSqlite(connectionString).Options, this);
}

/// <summary>Throws from the next explicit closing of a connection, once, as a faulty provider or interceptor might.</summary>
internal sealed class FailsTheNextClose : DbConnectionInterceptor
{
    public bool Armed { get; set; }

    public int Faults { get; private set; }

    public override ValueTask<InterceptionResult> ConnectionClosingAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
    {
        if (!Armed)
        {
            return ValueTask.FromResult(result);
        }

        Armed = false;
        Faults++;
        throw new InvalidOperationException("the connection failed to close");
    }
}

/// <summary>Failures that are not about the save itself: a connection that fails to close, a context that fails to dispose, a missing table, a context with no provider.</summary>
[TestClass]
public sealed class EfAuditWriterFaultTests
{
    [TestMethod]
    [Timeout(60_000)]
    public async Task AConnectionThatFailsToClose_ChangesNoReceiptAndDoesNotEscape()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        FailsTheNextClose close = new() { Armed = true };
        EfAuditWriter<AuditTestContext> writer = EfAuditWriterReceiptTests.NewWriter(file.NewFactory(b => b.AddInterceptors(close)));
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt first = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (first.Status, first.Reason));
        Assert.AreEqual(1, close.Faults, "the writer's closing of the save's connection did throw");

        // The second save violates the key: the closing fails on that path too, and the resolution read still follows.
        close.Armed = true;
        AuditReceipt retry = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry), (retry.Status, retry.Reason));
        Assert.AreEqual(2, close.Faults);
        Assert.AreEqual(1, file.RowCount());
        Assert.AreEqual(0, writer.InFlightWrites, "the slot is returned");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AContextThatFailsToDispose_AfterASuccessfulSave_DoesNotChangeTheReceiptOrEscape()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        DisposeFaultFactory factory = new(file.ConnectionString) { Faulting = true };
        EfAuditWriter<DisposeFaultContext> writer = new(factory, new EfAuditWriterOptions());
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason));
        Assert.IsTrue(receipt.IsCommittedFor(writer.WriterId, entry));
        Assert.AreEqual(1, factory.Faults, "the save context's disposal did throw");
        Assert.AreEqual(1, file.RowCount());
        Assert.AreEqual(0, writer.InFlightWrites, "the slot is returned");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ContextsThatFailToDispose_OnTheSavePathAndTheResolutionPath_DoNotChangeAnIdenticalRetrysReceipt()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        DisposeFaultFactory factory = new(file.ConnectionString);
        EfAuditWriter<DisposeFaultContext> writer = new(factory, new EfAuditWriterOptions());
        Web3AuditEvent entry = TestEvents.Numbered(1);
        AuditReceipt first = await writer.WriteAsync(entry, CancellationToken.None);
        factory.Faulting = true;

        // The second save violates the key, so the writer resolves with a read on a fresh context. Both contexts fail to dispose.
        AuditReceipt retry = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Committed, first.Status);
        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry), (retry.Status, retry.Reason));
        Assert.AreEqual(2, factory.Faults, "the save context and the resolution context both threw from DisposeAsync");
        Assert.AreEqual(1, file.RowCount());
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ContextsThatFailToDispose_DoNotChangeAConflictReceipt()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        DisposeFaultFactory factory = new(file.ConnectionString);
        EfAuditWriter<DisposeFaultContext> writer = new(factory, new EfAuditWriterOptions());
        Web3AuditEvent original = TestEvents.Numbered(1);
        Web3AuditEvent rebuilt = (EventSpec.Decision() with { EventId = original.EventId, ObservedAt = EventSpec.Observed.AddMilliseconds(1) }).Build();
        await writer.WriteAsync(original, CancellationToken.None);
        factory.Faulting = true;

        AuditReceipt conflict = await writer.WriteAsync(rebuilt, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Conflict), (conflict.Status, conflict.Reason));
        Assert.AreEqual(2, factory.Faults);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AMissingAuditTable_IsUnknownOnEveryWrite_BecauseTheResolutionReadFailsToo_NotALoudError()
    {
        using SqliteFile file = new(); // no schema: the host has not run its migrations
        CommandScript script = new();
        TestContextFactory factory = file.NewFactory(b => b.AddInterceptors(script));
        EfAuditWriter<AuditTestContext> writer = EfAuditWriterReceiptTests.NewWriter(factory);
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt first = await writer.WriteAsync(entry, CancellationToken.None);
        AuditReceipt second = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), (first.Status, first.Reason));
        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), (second.Status, second.Reason));
        Assert.AreEqual(2, script.Inserts, "each write tried to insert");
        Assert.AreEqual(2, script.Selects, "each write made its one resolution read, which failed too");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AContextWithNoProviderConfigured_ThrowsInvalidOperationThroughTheReturnedTask_NotAReceipt()
    {
        NoProviderFactory factory = new();
        EfAuditWriter<UnmappedContext> writer = new(factory, new EfAuditWriterOptions());

        Task<AuditReceipt> task = writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None).AsTask(); // nothing is thrown by the call: the exception arrives through the result
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => task);

        Assert.AreEqual(1, factory.Creates, "no resolution read follows a misconfiguration");
        Assert.AreEqual(0, writer.InFlightWrites);
    }

    private sealed class NoProviderFactory : IDbContextFactory<UnmappedContext>
    {
        private int _creates;

        public int Creates => Volatile.Read(ref _creates);

        public UnmappedContext CreateDbContext()
        {
            Interlocked.Increment(ref _creates);
            return new UnmappedContext(new DbContextOptions<UnmappedContext>());
        }
    }
}
