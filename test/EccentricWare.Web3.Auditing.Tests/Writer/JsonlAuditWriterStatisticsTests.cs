namespace EccentricWare.Web3.Auditing.Tests.Writer;

/// <summary>
/// <see cref="JsonlAuditWriter.GetStatistics"/> never waits for file I/O: it returns the counters as the last operation that
/// finished left them, all of one moment.
/// </summary>
[TestClass]
public sealed class JsonlAuditWriterStatisticsTests
{
    private static readonly int Line = TestEvents.Numbered(0).GetCanonicalEncodedSize() + 1;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static Task<AuditReceipt> WriteOnAnotherThread(JsonlAuditWriter writer, int number) =>
        Task.Run(() => writer.WriteAsync(TestEvents.Numbered(number), CancellationToken.None).AsTask());

    private static Task<JsonlAuditWriterStatistics> ReadOnAnotherThread(JsonlAuditWriter writer) =>
        Task.Run(writer.GetStatistics).WaitAsync(Patience);

    [TestMethod]
    [Timeout(60_000)]
    public async Task StatisticsReturnWhileAWriteIsStuck_AsTheLastFinishedOperationLeftThem()
    {
        using FaultInjector faults = new();
        using JsonlHarness harness = JsonlHarness.Create(faults: faults);
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        using ManualResetEventSlim gate = new(false);
        faults.WriteGate = gate;
        await faults.WriteEntered.WaitAsync(Patience); // the count the first write released
        Task<AuditReceipt> stuck = WriteOnAnotherThread(harness.Writer, 2);
        JsonlAuditWriterStatistics during;
        try
        {
            Assert.IsTrue(await faults.WriteEntered.WaitAsync(Patience));
            during = await ReadOnAnotherThread(harness.Writer);
        }
        finally
        {
            gate.Set();
        }

        await stuck;

        Assert.AreEqual((1L, (long)Line, 1L, (long)Line, (long)Line), (during.AppendedEvents, during.AppendedBytes, during.FilesCreated, during.CurrentFileBytes, during.TotalBytesOnDisk));
        Assert.AreEqual(2L, harness.Writer.GetStatistics().AppendedEvents);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task StatisticsReturnWhileARetentionPassIsStuck()
    {
        using FaultInjector faults = new();
        using SemaphoreSlim entered = new(0);
        using ManualResetEventSlim gate = new(false);
        faults.FailDelete = _ =>
        {
            entered.Release();
            gate.Wait();
            return false;
        };
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxEventBytes = Line - 1, MaxFileBytes = Line, MaxTotalBytes = Line }, faults);
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        Task<AuditReceipt> stuck = WriteOnAnotherThread(harness.Writer, 2); // rotates, and the quota deletes the first file
        JsonlAuditWriterStatistics during;
        try
        {
            Assert.IsTrue(await entered.WaitAsync(Patience));
            during = await ReadOnAnotherThread(harness.Writer);
        }
        finally
        {
            gate.Set();
        }

        await stuck;

        Assert.AreEqual((1L, 1L, 0L, (long)Line), (during.AppendedEvents, during.FilesCreated, during.QuotaDeletedFiles, during.TotalBytesOnDisk));
        Assert.AreEqual(1L, harness.Writer.GetStatistics().QuotaDeletedFiles);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task EverySnapshotTakenDuringWrites_IsOfOneMoment()
    {
        // No file fills, so no rotation or retention pass moves a counter while the sums below are compared.
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, RecentKeyWindow = 1, MaxFileBytes = long.MaxValue, MaxTotalBytes = long.MaxValue });
        using CancellationTokenSource stop = new();
        Task writing = Task.Run(async () =>
        {
            for (int i = 0; !stop.IsCancellationRequested; i++)
            {
                await harness.Writer.WriteAsync(TestEvents.Numbered(i % 1000), CancellationToken.None);
            }
        });

        try
        {
            for (int i = 0; i < 20_000 || harness.Writer.GetStatistics().AppendedEvents < 2000; i++)
            {
                JsonlAuditWriterStatistics s = harness.Writer.GetStatistics();
                Assert.AreEqual((s.AppendedEvents * Line, s.AppendedEvents * Line), (s.AppendedBytes, s.TotalBytesOnDisk));
                Assert.AreEqual(s.AppendedEvents * Line, s.CurrentFileBytes);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await writing;
        }
    }
}
