using Microsoft.Extensions.Logging;

namespace EccentricWare.Web3.Auditing.Tests.Diagnostics;

/// <summary>
/// What the JSONL writer logs: degraded, failed retention, a quota deletion and a file that cannot be opened, at once and then once a minute, outside its lock, with nothing of an
/// event, a path or a message, and with no receipt changed by the logger. Faults are injected and the clock is moved by hand.
/// </summary>
[TestClass]
public sealed class JsonlWriterDiagnosticsTests
{
    private static JsonlHarness Harness(ILogger? logger, FaultInjector? faults = null, Func<JsonlAuditWriterOptions, JsonlAuditWriterOptions>? configure = null) =>
        JsonlHarness.Create(
            path =>
            {
                JsonlAuditWriterOptions options = new() { DirectoryPath = path, WriterId = "jsonl:diag", Logger = logger };
                return configure?.Invoke(options) ?? options;
            },
            faults);

    private static JsonlAuditWriterOptions SmallFiles(JsonlAuditWriterOptions options) =>
        new() { DirectoryPath = options.DirectoryPath, WriterId = options.WriterId, Logger = options.Logger, MaxEventBytes = 1000, MaxFileBytes = 1001, MaxTotalBytes = 1001 };

    private static async Task<AuditReceipt> WriteAsync(JsonlHarness harness, int number = 1) =>
        await harness.Writer.WriteAsync(TestEvents.Numbered(number), CancellationToken.None);

    [TestMethod]
    [Timeout(60_000)]
    public async Task AFailedWrite_WarnsThatTheWriterIsDegraded_WithTheCauseAndTheExceptionsTypeOnly()
    {
        CapturingLogger log = new();
        using FaultInjector faults = new();
        faults.FaultWrite(1, StreamFault.ThrowBeforeWrite);
        using JsonlHarness harness = Harness(log, faults);

        AuditReceipt receipt = await harness.Writer.WriteAsync(DiagnosticAssertions.Canary(), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Unknown, receipt.Status);
        CapturedEntry entry = Assert.ContainsSingle(log.Entries);
        Assert.AreEqual((2000, "JsonlWriterDegraded"), (entry.Id.Id, entry.Id.Name));
        CollectionAssert.AreEqual(new[] { "WriterId", "Cause", "ExceptionType", "Suppressed" }, entry.Fields);
        Assert.AreEqual("jsonl:diag", entry["WriterId"]);
        Assert.AreEqual("WriteFailed", entry["Cause"]!.ToString());
        Assert.AreEqual("IOException", entry["ExceptionType"]);
        Assert.AreEqual(0L, entry["Suppressed"]);
        DiagnosticAssertions.CarriesNothing(entry, harness.Path, "audit-", ".jsonl");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task PersistentWriteFailures_AreOneEntryAMinute_WithTheSuppressedCount()
    {
        CapturingLogger log = new();
        using FaultInjector faults = new();
        using JsonlHarness harness = Harness(log, faults);
        const int Failures = 500;
        for (int i = 1; i <= Failures + 1; i++)
        {
            faults.FaultWrite(i, StreamFault.ThrowBeforeWrite);
        }

        for (int i = 0; i < Failures; i++)
        {
            Assert.AreEqual(AuditReceiptStatus.Unknown, (await WriteAsync(harness, i)).Status);
        }

        Assert.ContainsSingle(log.Entries);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        _ = await WriteAsync(harness, Failures);

        Assert.HasCount(2, log.Entries);
        Assert.AreEqual((long)Failures - 1, log.Entries[1]["Suppressed"]);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AFileThatCannotBeClosed_AndAnIncompleteTail_AreEachTheirOwnCause()
    {
        CapturingLogger log = new();
        using FaultInjector faults = new();
        using JsonlHarness harness = Harness(log, faults, SmallFiles);
        _ = await WriteAsync(harness);
        Assert.IsEmpty(log.Entries, "a healthy write logs nothing");

        faults.ThrowOnDispose = true;
        harness.Writer.Dispose();

        CapturedEntry closed = Assert.ContainsSingle(log.Entries);
        Assert.AreEqual("CloseFailed", closed["Cause"]!.ToString());
        Assert.AreEqual("IOException", closed["ExceptionType"]);

        // A restart over a file with a cut-off line.
        faults.ThrowOnDispose = false;
        File.AppendAllText(Assert.ContainsSingle(harness.Files()).Path, "{\"cut");
        CapturingLogger again = new();
        _ = harness.Restart(path => new JsonlAuditWriterOptions { DirectoryPath = path, WriterId = "jsonl:diag", Logger = again });

        CapturedEntry tail = Assert.ContainsSingle(again.Entries);
        Assert.AreEqual("IncompleteTail", tail["Cause"]!.ToString());
        Assert.IsNull(tail["ExceptionType"]);
        DiagnosticAssertions.CarriesNothing(tail, harness.Path, "cut");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task EachCauseOfDegradation_HasItsOwnLimit_SoOneDoesNotHideAnother()
    {
        CapturingLogger log = new();
        using FaultInjector faults = new();
        faults.FaultWrite(1, StreamFault.ThrowBeforeWrite);
        using JsonlHarness harness = Harness(log, faults);
        Assert.AreEqual(AuditReceiptStatus.Unknown, (await WriteAsync(harness, 1)).Status);
        Assert.AreEqual(AuditReceiptStatus.Accepted, (await WriteAsync(harness, 2)).Status);

        // Within the same minute, another cause.
        faults.ThrowOnDispose = true;
        harness.Writer.Dispose();

        CollectionAssert.AreEqual(new[] { "WriteFailed", "CloseFailed" }, log.Entries.Select(e => e["Cause"]!.ToString()).ToArray());
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AFailedDeletion_WarnsOfRetention_AndCountsTheOthersOfTheMinute()
    {
        CapturingLogger log = new();
        using FaultInjector faults = new() { FailDelete = _ => true };
        using JsonlHarness harness = Harness(log, faults, SmallFiles);

        for (int i = 0; i < 4; i++)
        {
            Assert.AreEqual(AuditReceiptStatus.Accepted, (await WriteAsync(harness, i)).Status, "retention never fails a write");
        }

        CapturedEntry entry = Assert.ContainsSingle(log.Entries);
        Assert.AreEqual((2001, "JsonlRetentionFailed"), (entry.Id.Id, entry.Id.Name));
        CollectionAssert.AreEqual(new[] { "WriterId", "ExceptionType", "Suppressed" }, entry.Fields);
        Assert.AreEqual("IOException", entry["ExceptionType"]);
        DiagnosticAssertions.CarriesNothing(entry, harness.Path, "audit-", ".jsonl");

        long failures = harness.Writer.GetStatistics().DeletionFailures;
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        _ = await WriteAsync(harness, 4);

        Assert.HasCount(2, log.Entries);
        long now = harness.Writer.GetStatistics().DeletionFailures;
        Assert.IsGreaterThan(failures, now);
        Assert.AreEqual(now - 2, log.Entries[1]["Suppressed"], "every failure but the two that made an entry");
    }

    // One line per file and a quota of one file: every write after the first deletes the file before it.
    private static JsonlAuditWriterOptions OneFileQuota(JsonlAuditWriterOptions options)
    {
        int record = DiagnosticAssertions.Canary().GetCanonicalEncodedSize();
        return new() { DirectoryPath = options.DirectoryPath, WriterId = options.WriterId, Logger = options.Logger, MaxEventBytes = record, MaxFileBytes = record + 1, MaxTotalBytes = record + 1 };
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AQuotaDeletion_IsWarnedOfOnceAMinute_WithTheSuppressedCountAndNothingElse()
    {
        CapturingLogger log = new();
        using JsonlHarness harness = Harness(log, configure: OneFileQuota);

        // The same canary event every time, with no window to answer it, so every deleted file held canaries.
        async Task WriteCanaryAsync()
        {
            _ = harness.Restart(path => OneFileQuota(new JsonlAuditWriterOptions { DirectoryPath = path, WriterId = "jsonl:diag", Logger = log }));
            Assert.AreEqual(AuditReceiptReason.Retained, (await harness.Writer.WriteAsync(DiagnosticAssertions.Canary(), CancellationToken.None)).Reason);
        }

        await WriteCanaryAsync();
        Assert.IsEmpty(log.Entries, "nothing is deleted yet");
        await WriteCanaryAsync();

        CapturedEntry entry = Assert.ContainsSingle(log.Entries);
        Assert.AreEqual((2003, "JsonlQuotaDeleted"), (entry.Id.Id, entry.Id.Name));
        CollectionAssert.AreEqual(new[] { "WriterId", "Suppressed" }, entry.Fields);
        Assert.AreEqual("jsonl:diag", entry["WriterId"]);
        Assert.AreEqual(0L, entry["Suppressed"]);
        DiagnosticAssertions.CarriesNothing(entry, harness.Path, "audit-", ".jsonl");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task QuotaDeletionsOfTheSameMinute_AreCountedFileByFile_AndDoNotDegradeTheWriter()
    {
        CapturingLogger log = new();
        using JsonlHarness harness = Harness(log, configure: SmallFiles);

        // Events long enough that each takes a file of its own under SmallFiles.
        int written = 0;
        while (harness.Writer.GetStatistics().QuotaDeletedFiles < 4)
        {
            _ = await WriteAsync(harness, written++);
        }

        Assert.ContainsSingle(log.Entries);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        while (harness.Writer.GetStatistics().QuotaDeletedFiles < 5)
        {
            _ = await WriteAsync(harness, written++);
        }

        Assert.HasCount(2, log.Entries);
        Assert.AreEqual(2003, log.Entries[1].Id.Id);
        Assert.AreEqual(3L, log.Entries[1]["Suppressed"], "every deleted file but the two that made an entry");
        Assert.IsFalse(harness.Writer.GetStatistics().IsDegraded, "a quota deletion is not damage");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task SeveralQuotaDeletionsInOneRotation_AreOneEntry_ThatCountsEveryOne()
    {
        using JsonlHarness harness = Harness(null);
        for (int i = 1; i <= 3; i++)
        {
            _ = await WriteAsync(harness, i);
            _ = harness.Restart();
        }

        CapturingLogger log = new();
        _ = harness.Restart(path => SmallFiles(new JsonlAuditWriterOptions { DirectoryPath = path, WriterId = "jsonl:diag", Logger = log }));
        _ = await WriteAsync(harness, 4);

        long deleted = harness.Writer.GetStatistics().QuotaDeletedFiles;
        Assert.IsGreaterThan(1L, deleted, "one rotation, several files over the quota");
        CapturedEntry entry = Assert.ContainsSingle(log.Entries);
        Assert.AreEqual(2003, entry.Id.Id);
        Assert.AreEqual(deleted - 1, entry["Suppressed"]);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AFileExpiredByAge_IsNotWarnedOf()
    {
        CapturingLogger log = new();
        using JsonlHarness harness = Harness(log);
        _ = await WriteAsync(harness, 1);
        harness.Clock.Advance(TimeSpan.FromDays(JsonlAuditWriterOptions.DefaultMaxFileAgeDays + 1));
        _ = harness.Restart(path => new JsonlAuditWriterOptions { DirectoryPath = path, WriterId = "jsonl:diag", Logger = log });

        _ = await WriteAsync(harness, 2);

        Assert.AreEqual(1L, harness.Writer.GetStatistics().ExpiredFiles);
        Assert.IsEmpty(log.Entries);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task SeveralDeletionsThatFailInOneRotation_AreOneEntry_ThatCountsEveryOne()
    {
        using FaultInjector faults = new();
        using JsonlHarness harness = Harness(null, faults);

        // Two files, each of a writer of its own, and both past their age by the time a third writer opens its first file.
        _ = await WriteAsync(harness, 1);
        _ = harness.Restart();
        _ = await WriteAsync(harness, 2);
        harness.Clock.Advance(TimeSpan.FromDays(JsonlAuditWriterOptions.DefaultMaxFileAgeDays + 1));
        faults.FailDelete = _ => true;
        CapturingLogger log = new();
        _ = harness.Restart(path => new JsonlAuditWriterOptions { DirectoryPath = path, WriterId = "jsonl:diag", Logger = log });

        _ = await WriteAsync(harness, 3);

        long failures = harness.Writer.GetStatistics().DeletionFailures;
        Assert.AreEqual(2L, failures, "one rotation, two files that cannot be deleted");
        CapturedEntry entry = Assert.ContainsSingle(log.Entries);
        Assert.AreEqual(2001, entry.Id.Id);
        Assert.AreEqual(failures - 1, entry["Suppressed"], "every failure but the one the entry is");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ADirectoryThatCannotBeListed_AndATailThatCannotBeRead_AreWarnedOfWithTheTypeAndNoPath()
    {
        if (!UnixModes.CanTestDeniedAccess)
        {
            Assert.Inconclusive("Needs Unix permissions and a process that does not bypass them.");
        }

        CapturingLogger log = new();
        using JsonlHarness harness = Harness(log);

        // Write and execute, no read: a file can be created in the directory but the directory cannot be listed.
        UnixModes.Set(harness.Path, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        AuditReceipt receipt;
        try
        {
            receipt = await WriteAsync(harness);
        }
        finally
        {
            UnixModes.Set(harness.Path, UnixModes.OwnerAll);
        }

        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status);
        CapturedEntry listing = Assert.ContainsSingle(log.Entries);
        Assert.AreEqual(2001, listing.Id.Id);
        Assert.AreEqual("UnauthorizedAccessException", listing["ExceptionType"]);
        DiagnosticAssertions.CarriesNothing(listing, harness.Path, "audit-", ".jsonl");

        harness.Writer.Dispose();
        string newest = Assert.ContainsSingle(harness.Files()).Path;
        UnixModes.Set(newest, UnixFileMode.None);
        CapturingLogger again = new();
        _ = harness.Restart(path => new JsonlAuditWriterOptions { DirectoryPath = path, WriterId = "jsonl:diag", Logger = again });

        CapturedEntry tail = Assert.ContainsSingle(again.Entries);
        Assert.AreEqual("TailUnreadable", tail["Cause"]!.ToString());
        Assert.AreEqual("UnauthorizedAccessException", tail["ExceptionType"]);
        DiagnosticAssertions.CarriesNothing(tail, harness.Path, "audit-", ".jsonl");
        UnixModes.Set(newest, UnixModes.OwnerReadWrite);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheLoggerRuns_AfterTheWritersLockAndAdmissionSlotAreGivenBack()
    {
        CapturingLogger log = new();
        using FaultInjector faults = new();
        faults.FaultWrite(1, StreamFault.ThrowBeforeWrite);
        faults.FaultWrite(2, StreamFault.ThrowBeforeWrite);
        using JsonlHarness harness = Harness(log, faults);
        List<(bool LockFree, int InFlight)> seen = [];
        log.OnLog = () =>
        {
            // GetStatistics takes the writer's lock, which another thread cannot enter while the writer holds it.
            Task<JsonlAuditWriterStatistics> other = Task.Run(harness.Writer.GetStatistics);
            seen.Add((other.Wait(TimeSpan.FromSeconds(30)), harness.Writer.InFlightWrites));
        };

        _ = await WriteAsync(harness);

        CollectionAssert.AreEqual(new[] { (true, 0) }, seen);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheLoggerRuns_AfterDisposeGivesBackTheWritersLock()
    {
        CapturingLogger log = new();
        using FaultInjector faults = new();
        using JsonlHarness harness = Harness(log, faults);
        Assert.AreEqual(AuditReceiptStatus.Accepted, (await WriteAsync(harness)).Status);
        List<bool> lockFree = [];

        // As above: another thread takes the writer's lock while the logger runs.
        log.OnLog = () => lockFree.Add(Task.Run(harness.Writer.GetStatistics).Wait(TimeSpan.FromSeconds(30)));
        faults.ThrowOnDispose = true;

        harness.Writer.Dispose();

        CollectionAssert.AreEqual(new[] { true }, lockFree);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ADirectoryThatIsGone_IsOneStorageWarningAMinute_WithTheSuppressedCount()
    {
        CapturingLogger log = new();
        using JsonlHarness harness = Harness(log);
        Directory.Delete(harness.Path, recursive: true);
        const int Failures = 500;

        for (int i = 0; i < Failures; i++)
        {
            AuditReceipt receipt = await harness.Writer.WriteAsync(DiagnosticAssertions.Canary(), CancellationToken.None);
            Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable), (receipt.Status, receipt.Reason));
        }

        CapturedEntry entry = Assert.ContainsSingle(log.Entries);
        Assert.AreEqual((2002, "JsonlWriterUnavailable"), (entry.Id.Id, entry.Id.Name));
        CollectionAssert.AreEqual(new[] { "WriterId", "ExceptionType", "Suppressed" }, entry.Fields);
        Assert.AreEqual("jsonl:diag", entry["WriterId"]);
        Assert.AreEqual("DirectoryNotFoundException", entry["ExceptionType"]);
        Assert.AreEqual(0L, entry["Suppressed"]);
        DiagnosticAssertions.CarriesNothing(entry, harness.Path, "audit-", ".jsonl", ".lock", "Could not find");
        Assert.IsFalse(harness.Writer.GetStatistics().IsDegraded);

        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        _ = await WriteAsync(harness);

        Assert.HasCount(2, log.Entries);
        Assert.AreEqual((long)Failures - 1, log.Entries[1]["Suppressed"]);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AFileThatCannotBeOpened_HasItsOwnLimit_SoAFailedWriteOfTheSameMinuteDoesNotHideIt()
    {
        CapturingLogger log = new();
        using FaultInjector faults = new();
        faults.FaultWrite(1, StreamFault.ThrowBeforeWrite);
        using JsonlHarness harness = Harness(log, faults);

        Assert.AreEqual(AuditReceiptStatus.Unknown, (await WriteAsync(harness, 1)).Status);
        faults.FailNextOpens(1);
        Assert.AreEqual(AuditReceiptReason.StorageUnavailable, (await WriteAsync(harness, 2)).Reason);

        CollectionAssert.AreEqual(new[] { 2000, 2002 }, log.Entries.Select(e => e.Id.Id).ToArray());
    }

    // Writes with the directory gone and then back, returning what the writer answered and counted.
    private static async Task<List<string>> UnavailableScenarioAsync(ILogger? logger)
    {
        using JsonlHarness harness = Harness(logger);
        List<string> receipts = [];
        Directory.Delete(harness.Path, recursive: true);
        foreach (int number in new[] { 1, 2, 3 })
        {
            if (number == 3)
            {
                Directory.CreateDirectory(harness.Path);
            }

            AuditReceipt receipt = await WriteAsync(harness, number);
            receipts.Add($"{receipt.Status}/{receipt.Reason}");
        }

        JsonlAuditWriterStatistics statistics = harness.Writer.GetStatistics();
        receipts.Add($"{statistics.IsDegraded} {statistics.StorageUnavailableWrites} {statistics.AppendedEvents}");
        return receipts;
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ALoggerThatIsAbsentDisabledOrThrowing_ChangesNoStorageRefusal()
    {
        CapturingLogger enabled = new();
        CapturingLogger disabled = new() { MinimumLevel = LogLevel.Error };

        List<string> without = await UnavailableScenarioAsync(null);

        CollectionAssert.AreEqual(new[] { "Failed/StorageUnavailable", "Failed/StorageUnavailable", "Accepted/Retained", "False 2 1" }, without);
        CollectionAssert.AreEqual(without, await UnavailableScenarioAsync(enabled));
        CollectionAssert.AreEqual(without, await UnavailableScenarioAsync(disabled));
        CollectionAssert.AreEqual(without, await UnavailableScenarioAsync(new CapturingLogger { ThrowOnLog = new InvalidOperationException() }));
        CollectionAssert.AreEqual(without, await UnavailableScenarioAsync(new CapturingLogger { ThrowOnIsEnabled = new InvalidOperationException() }));
        Assert.AreEqual(2002, Assert.ContainsSingle(enabled.Entries).Id.Id);
        Assert.IsEmpty(disabled.Entries);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ALoggerStuckOnAStorageWarning_HoldsNoLockOrAdmissionSlot()
    {
        CapturingLogger log = new();
        using JsonlHarness harness = Harness(log, configure: options => new() { DirectoryPath = options.DirectoryPath, WriterId = options.WriterId, Logger = options.Logger, MaxWaitingWrites = 0 });
        Directory.Delete(harness.Path, recursive: true);
        using StuckSink sink = new(log);

        Task<AuditReceipt> first = Task.Run(() => WriteAsync(harness, 1));
        try
        {
            await sink.Entered.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.AreEqual(0, harness.Writer.InFlightWrites);
            AuditReceipt second = await Task.Run(() => WriteAsync(harness, 2)).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.AreEqual(AuditReceiptReason.StorageUnavailable, second.Reason);
            Assert.AreEqual(2L, harness.Writer.GetStatistics().StorageUnavailableWrites);
            Assert.IsFalse(first.IsCompleted);
        }
        finally
        {
            sink.Release();
        }

        Assert.AreEqual(AuditReceiptReason.StorageUnavailable, (await first).Reason);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ADisabledLogger_IsSilentAndAddsNothingToAStorageRefusal()
    {
        Web3AuditEvent refused = TestEvents.Numbered(1);
        _ = refused.ContentFingerprint;
        IOException failure = new("injected");
        CapturingLogger silent = new() { MinimumLevel = LogLevel.Error };
        using TempDirectory directory = new();
        JsonlAuditWriter Refusing(string name, ILogger? logger) =>
            new(new JsonlAuditWriterOptions { DirectoryPath = directory.Combine(name), Logger = logger }, new ManualClock(DateTimeOffset.UnixEpoch), _ => throw failure, null);

        using (JsonlAuditWriter quiet = Refusing("silent", silent))
        {
            Assert.AreEqual(AuditReceiptReason.StorageUnavailable, quiet.WriteAsync(refused, CancellationToken.None).ResultBlocking().Reason);
        }

        Assert.IsEmpty(silent.Entries);

        // No logger, a disabled one and an enabled one within its minute, over directories whose paths are equally long.
        using JsonlAuditWriter none = Refusing("a", null);
        using JsonlAuditWriter disabled = Refusing("b", new DiscardingLogger(enabled: false));
        using JsonlAuditWriter enabled = Refusing("c", new DiscardingLogger());
        JsonlAuditWriter[] writers = [none, disabled, enabled];
        foreach (JsonlAuditWriter writer in writers)
        {
            Assert.AreEqual(AuditReceiptReason.StorageUnavailable, writer.WriteAsync(refused, CancellationToken.None).ResultBlocking().Reason);
        }

        long[] bytes = Allocations.SmallestBatches([.. writers.Select(writer => new Action<int>(_ => GC.KeepAlive(writer.WriteAsync(refused, CancellationToken.None).ResultBlocking())))]);

        // No more, not the same: the path throws, and the JIT can make the first writer measured allocate 24 bytes more for a while.
        Assert.AreNotEqual(0L, bytes[0]);
        Assert.IsLessThanOrEqualTo(bytes[0], bytes[1], "a disabled logger");
        Assert.IsLessThanOrEqualTo(bytes[0], bytes[2], "an enabled one, within its minute");
    }

    // One run through every other JSONL diagnostic, returning what the writer answered.
    private static async Task<List<string>> ScenarioAsync(ILogger? logger)
    {
        using FaultInjector faults = new() { FailDelete = _ => true };
        faults.FaultWrite(2, StreamFault.PartialWriteThenThrow);
        using JsonlHarness harness = Harness(logger, faults, SmallFiles);
        List<string> receipts = [];
        foreach (int number in new[] { 1, 2, 3, 3, 4 })
        {
            AuditReceipt receipt = await WriteAsync(harness, number);
            receipts.Add($"{receipt.Status}/{receipt.Reason}");
        }

        faults.ThrowOnDispose = true;
        harness.Writer.Dispose();
        JsonlAuditWriterStatistics statistics = harness.Writer.GetStatistics();
        receipts.Add($"{statistics.IsDegraded} {statistics.DeletionFailures} {statistics.UnknownWrites} {statistics.AppendedEvents}");
        return receipts;
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ALoggerThatIsAbsentDisabledOrThrowing_ChangesNoReceiptAndNoCounter()
    {
        CapturingLogger enabled = new();
        CapturingLogger disabled = new() { MinimumLevel = LogLevel.Error };

        List<string> without = await ScenarioAsync(null);
        List<string> with = await ScenarioAsync(enabled);
        List<string> off = await ScenarioAsync(disabled);
        List<string> throwingLog = await ScenarioAsync(new CapturingLogger { ThrowOnLog = new InvalidOperationException() });
        List<string> throwingIsEnabled = await ScenarioAsync(new CapturingLogger { ThrowOnIsEnabled = new InvalidOperationException() });

        CollectionAssert.Contains(without, "Unknown/None");
        CollectionAssert.AreEqual(without, with);
        CollectionAssert.AreEqual(without, off);
        CollectionAssert.AreEqual(without, throwingLog);
        CollectionAssert.AreEqual(without, throwingIsEnabled);
        Assert.IsNotEmpty(enabled.Entries);
        Assert.IsEmpty(disabled.Entries);
    }

    // Writes under a quota of one file, returning what the writer answered and counted.
    private static async Task<List<string>> QuotaScenarioAsync(ILogger? logger)
    {
        using JsonlHarness harness = Harness(logger, configure: SmallFiles);
        List<string> receipts = [];
        foreach (int number in new[] { 1, 2, 3, 1, 4, 4 })
        {
            AuditReceipt receipt = await WriteAsync(harness, number);
            receipts.Add($"{receipt.Status}/{receipt.Reason}");
        }

        JsonlAuditWriterStatistics statistics = harness.Writer.GetStatistics();
        receipts.Add($"{statistics.IsDegraded} {statistics.QuotaDeletedFiles} {statistics.QuotaDeletedBytes} {statistics.AppendedEvents}");
        return receipts;
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ALoggerThatIsAbsentDisabledOrThrowing_ChangesNoQuotaDeletion()
    {
        CapturingLogger enabled = new();
        CapturingLogger disabled = new() { MinimumLevel = LogLevel.Error };

        List<string> without = await QuotaScenarioAsync(null);

        CollectionAssert.AreEqual(without, await QuotaScenarioAsync(enabled));
        CollectionAssert.AreEqual(without, await QuotaScenarioAsync(disabled));
        CollectionAssert.AreEqual(without, await QuotaScenarioAsync(new CapturingLogger { ThrowOnLog = new InvalidOperationException() }));
        CollectionAssert.AreEqual(without, await QuotaScenarioAsync(new CapturingLogger { ThrowOnIsEnabled = new InvalidOperationException() }));
        Assert.AreEqual(2003, Assert.ContainsSingle(enabled.Entries).Id.Id);
        Assert.IsEmpty(disabled.Entries);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AHealthyWrite_AllocatesTheSame_WithNoLoggerADisabledOneAndAnEnabledOne()
    {
        Web3AuditEvent entry = TestEvents.Decision("evt-1");
        List<long> bytes = [];
        foreach (ILogger? logger in new ILogger?[] { null, new DiscardingLogger(enabled: false), new DiscardingLogger() })
        {
            using JsonlHarness harness = Harness(logger);
            _ = await harness.Writer.WriteAsync(entry, CancellationToken.None);

            // An identical retry is answered from the window: the whole call without the file.
            bytes.Add(Allocations.SmallestBatch(_ => GC.KeepAlive(harness.Writer.WriteAsync(entry, CancellationToken.None).ResultBlocking())));
        }

        Assert.AreNotEqual(0L, bytes[0]);
        Assert.AreEqual(bytes[0], bytes[1]);
        Assert.AreEqual(bytes[0], bytes[2]);
    }
}
