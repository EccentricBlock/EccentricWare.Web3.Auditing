using Microsoft.Extensions.Logging;

namespace EccentricWare.Web3.Auditing.Tests.Writer;

/// <summary>
/// The recent-key window and retention. A duplicate retry (and a conflict) may rest only on a line that is still on disk: when
/// retention deletes the file that holds an event, the writer forgets that event's key, so a retry is a new write.
/// </summary>
[TestClass]
public sealed class JsonlAuditWriterRetentionWindowTests
{
    private static readonly int Record = TestEvents.Numbered(0).GetCanonicalEncodedSize();
    private static readonly int Line = Record + 1;

    // One line per file, so every write rotates and retention runs on every write.
    private static Func<string, JsonlAuditWriterOptions> OneLinePerFile(long maxTotalBytes, int window, TimeSpan? maxAge = null, ILogger? logger = null) =>
        dir => new JsonlAuditWriterOptions
        {
            DirectoryPath = dir,
            MaxEventBytes = Record,
            MaxFileBytes = Line,
            MaxTotalBytes = maxTotalBytes,
            RecentKeyWindow = window,
            MaxFileAge = maxAge ?? TimeSpan.FromDays(30),
            Logger = logger,
        };

    private static bool OnDisk(JsonlHarness harness, int n) =>
        harness.AllLines().Any(l => l.Contains($"evt-{n:D8}", StringComparison.Ordinal));

    private static int CopiesOnDisk(JsonlHarness harness, int n) =>
        harness.AllLines().Count(l => l.Contains($"evt-{n:D8}", StringComparison.Ordinal));

    private static async Task<AuditReceipt> WriteAsync(JsonlHarness harness, int n) =>
        await harness.Writer.WriteAsync(TestEvents.Numbered(n), CancellationToken.None);

    [TestMethod]
    public async Task ADuplicateRetry_OfAnEventWhoseFileRetentionDeleted_IsNotAcceptedAsRetained()
    {
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions
        {
            DirectoryPath = dir,
            MaxEventBytes = Record,
            MaxFileBytes = Line,
            MaxTotalBytes = 2L * Line,
            RecentKeyWindow = 1000,
        });
        Web3AuditEvent first = TestEvents.Numbered(1);
        for (int i = 1; i <= 5; i++)
        {
            AuditReceipt r = await harness.Writer.WriteAsync(TestEvents.Numbered(i), CancellationToken.None);
            Assert.AreEqual(AuditReceiptReason.Retained, r.Reason);
        }

        Assert.IsFalse(OnDisk(harness, 1), "precondition: the only copy was deleted by the quota");
        Assert.IsGreaterThan(0, harness.Writer.GetStatistics().QuotaDeletedFiles);

        AuditReceipt retry = await harness.Writer.WriteAsync(first, CancellationToken.None);

        Assert.IsFalse(
            retry.Status == AuditReceiptStatus.Accepted && retry.Reason == AuditReceiptReason.DuplicateRetry && !OnDisk(harness, 1),
            "ACCEPTED / DuplicateRetry was returned for an event that is on no disk file");
        Assert.AreEqual(AuditReceiptStatus.Accepted, retry.Status);
        Assert.AreEqual(AuditReceiptReason.Retained, retry.Reason, "the event is written again: it is a new write");
        Assert.AreEqual(1, CopiesOnDisk(harness, 1));
        Assert.AreEqual(0, harness.Writer.GetStatistics().DuplicateRetries);
    }

    [TestMethod]
    public async Task ADuplicateRetry_OfAnEventWhoseFileExpiredByAge_IsWrittenAgain()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        TimeSpan age = TimeSpan.FromHours(1);
        using JsonlHarness harness = JsonlHarness.Create(OneLinePerFile(100L * Line, window: 1000, age), clock: new ManualClock(now));
        await WriteAsync(harness, 1);
        await WriteAsync(harness, 2);
        File.SetLastWriteTimeUtc(harness.Files()[0].Path, (now - age).UtcDateTime.AddTicks(-1));
        await WriteAsync(harness, 3); // rotation: the file that holds event 1 expires
        Assert.IsFalse(OnDisk(harness, 1), "precondition: expired by age");
        Assert.AreEqual(1, harness.Writer.GetStatistics().ExpiredFiles);

        AuditReceipt retryOfExpired = await WriteAsync(harness, 1);

        Assert.AreEqual(AuditReceiptStatus.Accepted, retryOfExpired.Status);
        Assert.AreEqual(AuditReceiptReason.Retained, retryOfExpired.Reason, "the only copy expired, so the retry is a new write");
        Assert.AreEqual(1, CopiesOnDisk(harness, 1));
        Assert.AreEqual(0, harness.Writer.GetStatistics().DuplicateRetries);
    }

    [TestMethod]
    public async Task ARetryOfAnEventStillOnDisk_IsStillADuplicateRetry_AfterRetentionDeletedOtherFiles()
    {
        // Three files fit (two closed plus the current one). Five events leave events 3, 4 and 5 on disk.
        using JsonlHarness harness = JsonlHarness.Create(OneLinePerFile(3L * Line, window: 1000));
        for (int i = 1; i <= 5; i++)
        {
            await WriteAsync(harness, i);
        }

        Assert.AreEqual(2, harness.Writer.GetStatistics().QuotaDeletedFiles);
        Assert.IsFalse(OnDisk(harness, 2));
        long before = harness.BytesOnDisk();

        foreach (int n in new[] { 5, 4, 3 })
        {
            AuditReceipt retry = await WriteAsync(harness, n);
            Assert.AreEqual(AuditReceiptStatus.Accepted, retry.Status, $"event {n}");
            Assert.AreEqual(AuditReceiptReason.DuplicateRetry, retry.Reason, $"event {n} is on disk, so the window still recognises it");
        }

        Assert.AreEqual(before, harness.BytesOnDisk(), "a duplicate writes nothing");
        Assert.AreEqual(3, harness.Writer.GetStatistics().DuplicateRetries);
    }

    [TestMethod]
    public async Task AConflictIsNeverDecidedFromAKeyWhoseLineWasDeleted()
    {
        using JsonlHarness harness = JsonlHarness.Create(OneLinePerFile(2L * Line, window: 1000));
        for (int i = 1; i <= 5; i++)
        {
            await WriteAsync(harness, i);
        }

        Assert.IsFalse(OnDisk(harness, 1), "precondition: the line for event 1 was deleted");
        Web3AuditEvent differentContent = (EventSpec.Decision() with { EventId = "evt-00000001", RequestReference = "req:9f2d" }).Build(); // the same size, so it is not oversized

        AuditReceipt receipt = await harness.Writer.WriteAsync(differentContent, CancellationToken.None);

        Assert.AreNotEqual(AuditReceiptReason.Conflict, receipt.Reason, "the stale key must not reject it as a conflict");
        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status);
        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
        Assert.AreEqual(0, harness.Writer.GetStatistics().RejectedConflicts);
    }

    [TestMethod]
    public async Task AKeyWhoseFileCouldNotBeDeleted_StaysInTheWindow_BecauseItsLineIsStillOnDisk()
    {
        using FaultInjector faults = new();
        using JsonlHarness harness = JsonlHarness.Create(OneLinePerFile(2L * Line, window: 1000), faults);
        await WriteAsync(harness, 1);
        string firstFile = harness.Files()[0].Path;
        faults.FailDelete = path => path == firstFile;
        for (int i = 2; i <= 4; i++)
        {
            await WriteAsync(harness, i);
        }

        Assert.IsTrue(File.Exists(firstFile), "precondition: the deletion failed");
        Assert.AreEqual(0, harness.Writer.GetStatistics().QuotaDeletedFiles);

        AuditReceipt retry = await WriteAsync(harness, 1);

        Assert.AreEqual(AuditReceiptReason.DuplicateRetry, retry.Reason, "the line is still there, so the retry is a duplicate");
    }

    [TestMethod]
    public async Task AKeyWhoseFileCouldNotBeDeletedByAge_StaysInTheWindow_BecauseItsLineIsStillOnDisk()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        TimeSpan age = TimeSpan.FromHours(1);
        using FaultInjector faults = new();
        using JsonlHarness harness = JsonlHarness.Create(OneLinePerFile(100L * Line, window: 1000, age), faults, new ManualClock(now));
        await WriteAsync(harness, 1);
        await WriteAsync(harness, 2);
        string firstFile = harness.Files()[0].Path;
        File.SetLastWriteTimeUtc(firstFile, (now - age).UtcDateTime.AddTicks(-1));
        faults.FailDelete = path => path == firstFile;

        await WriteAsync(harness, 3); // rotation: the file that holds event 1 is due to expire, and its deletion fails

        Assert.IsTrue(File.Exists(firstFile), "precondition: the age deletion failed");
        Assert.AreEqual(0, harness.Writer.GetStatistics().ExpiredFiles);
        Assert.AreEqual(1, harness.Writer.GetStatistics().DeletionFailures);

        AuditReceipt retry = await WriteAsync(harness, 1);

        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry), (retry.Status, retry.Reason), "the line is still on disk, so the key stays and the retry is a duplicate");
        Assert.AreEqual(1, CopiesOnDisk(harness, 1));
    }

    [TestMethod]
    public async Task AFileAnotherProgramRemovedBeforeItsAgeDeletion_IsNotCountedAsExpired_AndItsKeyIsForgotten()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        TimeSpan age = TimeSpan.FromHours(1);
        using FaultInjector faults = new();
        using JsonlHarness harness = JsonlHarness.Create(OneLinePerFile(100L * Line, window: 1000, age), faults, new ManualClock(now));
        await WriteAsync(harness, 1);
        await WriteAsync(harness, 2);
        string[] files = [.. harness.Files().Select(f => f.Path)];
        foreach (string file in files)
        {
            File.SetLastWriteTimeUtc(file, (now - age).UtcDateTime.AddTicks(-1));
        }

        // Both are listed as due. The second is removed while the first is being deleted.
        faults.FailDelete = path =>
        {
            if (path == files[0])
            {
                File.Delete(files[1]);
            }

            return false;
        };
        await WriteAsync(harness, 3);

        JsonlAuditWriterStatistics s = harness.Writer.GetStatistics();
        Assert.AreEqual((1L, (long)Line), (s.ExpiredFiles, s.ExpiredBytes), "only the file the writer deleted");
        Assert.AreEqual((0L, false), (s.DeletionFailures, s.IsDegraded));
        Assert.AreEqual(Line, s.TotalBytesOnDisk, "the removed file is not counted as kept either");
        Assert.AreEqual(AuditReceiptReason.Retained, (await WriteAsync(harness, 2)).Reason, "its line is gone, so the retry is a new write");
    }

    [TestMethod]
    public async Task AFileAnotherProgramRemovedBeforeItsQuotaDeletion_IsNotCounted_AndNoFurtherFileIsDeletedForItsBytes()
    {
        using FaultInjector faults = new();
        using JsonlHarness harness = JsonlHarness.Create(OneLinePerFile(100L * Line, window: 1000), faults);
        for (int i = 1; i <= 4; i++)
        {
            await WriteAsync(harness, i);
        }

        string[] files = [.. harness.Files().Select(f => f.Path)];
        _ = harness.Restart(OneLinePerFile(3L * Line, window: 1000)); // room for two closed files of the four

        // The quota would delete the two oldest. The second is removed while the first is being deleted.
        faults.FailDelete = path =>
        {
            if (path == files[0])
            {
                File.Delete(files[1]);
            }

            return false;
        };
        await WriteAsync(harness, 5);

        JsonlAuditWriterStatistics s = harness.Writer.GetStatistics();
        Assert.AreEqual((1L, (long)Line), (s.QuotaDeletedFiles, s.QuotaDeletedBytes), "only the file the writer deleted");
        Assert.AreEqual((0L, false), (s.DeletionFailures, s.IsDegraded));
        Assert.AreEqual(3L * Line, s.TotalBytesOnDisk);
        CollectionAssert.AreEqual(new[] { files[2], files[3] }, harness.Files().Select(f => f.Path).Take(2).ToArray());
    }

    [TestMethod]
    public async Task AFileAnotherProgramRemovedBeforeItsQuotaDeletion_IsNotWarnedOf_AndItsKeyIsForgotten()
    {
        CapturingLogger log = new();
        using FaultInjector faults = new();
        using JsonlHarness harness = JsonlHarness.Create(OneLinePerFile(3L * Line, window: 1000, logger: log), faults);
        for (int i = 1; i <= 3; i++)
        {
            await WriteAsync(harness, i);
        }

        string[] files = [.. harness.Files().Select(f => f.Path)];
        faults.FailDelete = _ => true; // the pass stops, so the next one has two files to delete
        await WriteAsync(harness, 4);
        int before = log.Entries.Count;

        // The second is removed while the first is being deleted.
        faults.FailDelete = path =>
        {
            if (path == files[0])
            {
                File.Delete(files[1]);
            }

            return false;
        };
        await WriteAsync(harness, 5);

        Assert.AreEqual(1L, harness.Writer.GetStatistics().QuotaDeletedFiles, "only the file the writer deleted");
        CapturedEntry entry = Assert.ContainsSingle(log.Entries.Skip(before));
        Assert.AreEqual((2003, 0L), (entry.Id.Id, (long)entry["Suppressed"]!), "the removed file is not warned of");
        Assert.AreEqual(AuditReceiptReason.Retained, (await WriteAsync(harness, 2)).Reason, "its line is gone, so the retry is a new write");
    }

    [TestMethod]
    public async Task AfterAMiddleKeyIsForgotten_TheWindowKeepsTheSurvivorsInOrder_SoTheOldestIsStillEvictedFirst()
    {
        // Window of three, one line per file. Writing 4 expires event 2's file (only that one), so the window holds 1, 3, 4. Writing 5
        // then evicts the oldest survivor, event 1. A forget pass that skipped or reordered a key would evict event 3 instead.
        DateTimeOffset now = DateTimeOffset.UtcNow;
        TimeSpan age = TimeSpan.FromHours(1);
        using JsonlHarness harness = JsonlHarness.Create(OneLinePerFile(100L * Line, window: 3, age), clock: new ManualClock(now));
        for (int i = 1; i <= 3; i++)
        {
            await WriteAsync(harness, i);
        }

        File.SetLastWriteTimeUtc(harness.Files()[1].Path, (now - age).UtcDateTime.AddTicks(-1));
        await WriteAsync(harness, 4); // retention expires the file of event 2 only
        await WriteAsync(harness, 5); // the window is full: the oldest remembered key goes
        Assert.IsFalse(OnDisk(harness, 2), "precondition: event 2's file expired");
        Assert.AreEqual(1, harness.Writer.GetStatistics().ExpiredFiles);

        // Duplicates do not change the window, so these checks do not disturb each other.
        foreach (int n in new[] { 3, 4, 5 })
        {
            Assert.AreEqual(AuditReceiptReason.DuplicateRetry, (await WriteAsync(harness, n)).Reason, $"event {n} is among the three newest");
        }

        AuditReceipt first = await WriteAsync(harness, 1);
        Assert.AreEqual(AuditReceiptReason.Retained, first.Reason, "event 1 was evicted from the window as the oldest key, although its line is still on disk");
        Assert.AreEqual(2, CopiesOnDisk(harness, 1));
    }

    [TestMethod]
    public async Task AfterAKeyIsDropped_TheWindowStillEvictsOldestFirst_AndARewrittenKeyIsRememberedAgain()
    {
        // A window of five keys but room for only three files: writing event 4 deletes the file of event 1.
        using JsonlHarness harness = JsonlHarness.Create(OneLinePerFile(3L * Line, window: 5));
        for (int i = 1; i <= 4; i++)
        {
            await WriteAsync(harness, i);
        }

        Assert.IsFalse(OnDisk(harness, 1), "precondition");
        Assert.AreEqual(AuditReceiptReason.Retained, (await WriteAsync(harness, 1)).Reason, "event 1 was deleted: written again"); // deletes event 2's file
        Assert.IsFalse(OnDisk(harness, 2), "precondition");

        // On disk now: events 3, 4 and 1 (the rewrite). All three are remembered, and the rewritten key once.
        Assert.AreEqual(AuditReceiptReason.DuplicateRetry, (await WriteAsync(harness, 1)).Reason, "the rewritten key is remembered");
        Assert.AreEqual(AuditReceiptReason.DuplicateRetry, (await WriteAsync(harness, 4)).Reason);
        Assert.AreEqual(AuditReceiptReason.DuplicateRetry, (await WriteAsync(harness, 3)).Reason);
        Assert.AreEqual(1, CopiesOnDisk(harness, 1));
        Assert.AreEqual(AuditReceiptReason.Retained, (await WriteAsync(harness, 2)).Reason, "event 2 was deleted: written again");
    }

    [TestMethod]
    public async Task AcrossManyRotations_ADuplicateRetryIsNeverReturnedForALineThatIsNotOnDisk_AndARecentLineThatIsAlwaysIs()
    {
        // One line per file and room for three files, so the six-key window reaches past what retention keeps.
        const int window = 6;
        using JsonlHarness harness = JsonlHarness.Create(OneLinePerFile(3L * Line, window));
        Random random = new(20260224);
        List<int> written = []; // the keys of every Retained write, in order
        for (int step = 0; step < 400; step++)
        {
            int n = random.Next(0, 14);
            bool onDisk = OnDisk(harness, n);
            bool inLastWritten = written.TakeLast(window).Contains(n);

            AuditReceipt receipt = await WriteAsync(harness, n);

            Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status, $"step {step}, event {n}");
            if (receipt.Reason == AuditReceiptReason.DuplicateRetry)
            {
                Assert.IsTrue(onDisk, $"step {step}: DuplicateRetry for event {n}, which is on no disk file");
            }
            else
            {
                Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason, $"step {step}");
                Assert.IsFalse(onDisk && inLastWritten, $"step {step}: event {n} was among the last {window} written and is on disk, so it must be a duplicate");
                written.Add(n);
                Assert.IsTrue(OnDisk(harness, n), $"step {step}: a Retained line is on disk");
            }
        }

        Assert.IsGreaterThan(0, harness.Writer.GetStatistics().QuotaDeletedFiles, "the run exercised retention");
        Assert.IsGreaterThan(0, harness.Writer.GetStatistics().DuplicateRetries, "and the window");
    }

    [TestMethod]
    public async Task ADuplicateDoesNotRefreshTheWindow_AndTheWindowEvictsInTheOrderTheKeysWereWritten()
    {
        // The decision-log row: "A duplicate does not refresh the window". With a window of three, keys A B C fill it. Duplicates
        // of A must not move A to the newest place, so writing D evicts A (not B).
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, RecentKeyWindow = 3 });
        for (int i = 1; i <= 3; i++)
        {
            await WriteAsync(harness, i);
        }

        for (int i = 0; i < 4; i++)
        {
            Assert.AreEqual(AuditReceiptReason.DuplicateRetry, (await WriteAsync(harness, 1)).Reason);
        }

        Assert.AreEqual(AuditReceiptReason.Retained, (await WriteAsync(harness, 4)).Reason);

        // Duplicates do not change the window, so these checks do not disturb each other. B, C and D are still in it.
        Assert.AreEqual(AuditReceiptReason.DuplicateRetry, (await WriteAsync(harness, 2)).Reason, "B was not evicted early");
        Assert.AreEqual(AuditReceiptReason.DuplicateRetry, (await WriteAsync(harness, 3)).Reason);
        Assert.AreEqual(AuditReceiptReason.DuplicateRetry, (await WriteAsync(harness, 4)).Reason);
        Assert.AreEqual(AuditReceiptReason.Retained, (await WriteAsync(harness, 1)).Reason, "A was evicted as the oldest key, as if it had never been retried");
    }

    [TestMethod]
    public async Task OnceTheQuotaHasStartedDeleting_TheBytesOnDisk_NeverFallBelowTheQuotaMinusTwoFiles()
    {
        // The sizing rule in the documentation: after a pass the closed files hold more than MaxTotalBytes - 2 x MaxFileBytes, because
        // the pass stops as soon as the closed files plus one file fit, and no file is larger than MaxFileBytes.
        long fileBytes = 4L * Line;
        long quota = 10L * Line;
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions
        {
            DirectoryPath = dir,
            MaxEventBytes = Record,
            MaxFileBytes = fileBytes,
            MaxTotalBytes = quota,
            RecentKeyWindow = 1000,
        });

        for (int i = 0; i < 200; i++)
        {
            await WriteAsync(harness, i);
            if (harness.Writer.GetStatistics().QuotaDeletedFiles > 0)
            {
                Assert.IsGreaterThan(quota - (2 * fileBytes), harness.BytesOnDisk(), $"after write {i}");
                Assert.IsLessThanOrEqualTo(quota, harness.BytesOnDisk(), $"after write {i}");
            }
        }

        Assert.IsGreaterThan(0, harness.Writer.GetStatistics().QuotaDeletedFiles);
    }

    [TestMethod]
    public async Task RetentionDeletesAFileAnotherWriterHoldsOpen_BecauseItSparesOnlyItsOwnCurrentFile()
    {
        // What happens when two writers share a directory because the lock did not stop the second: the second writer's retention sees
        // the first's live file as a closed file. A file held open with the sharing the writer uses stands for it.
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows will not delete a file that is open for writing, so retention cannot delete it there.");
        }

        using TempDirectory dir = new();
        string other = dir.Combine("audit-20200101T000000000Z-000000.jsonl");
        using FileStream held = new(other, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        held.Write(JsonlHarness.ExpectedLine(TestEvents.Numbered(900)));
        held.Flush();
        using JsonlAuditWriter writer = JsonlHarness.NewWriter(OneLinePerFile(2L * Line, window: 1000)(dir.Path), new ManualClock(DateTimeOffset.UtcNow), null);

        await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        Assert.IsTrue(File.Exists(other), "room for it so far");
        await writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);

        Assert.IsFalse(File.Exists(other), "the quota deleted a file that another writer holds open and is still writing to");
        Assert.AreEqual(1, writer.GetStatistics().QuotaDeletedFiles);
    }
}
