namespace EccentricWare.Web3.Auditing.Tests.Writer;

/// <summary>
/// Rotation by size, the storage quota (oldest closed files first, the current file never), expiry by age on rotation with an
/// injected clock, the deletion counters and the rule that a failed deletion never fails an append.
/// </summary>
[TestClass]
public sealed class JsonlAuditWriterRotationTests
{
    // Every Numbered event has the same size, so a file of N lines is exactly N * Line bytes.
    private static readonly int Record = TestEvents.Numbered(0).GetCanonicalEncodedSize();
    private static readonly int Line = Record + 1;

    private static Func<string, JsonlAuditWriterOptions> Limits(long maxFileBytes, long maxTotalBytes, TimeSpan? maxAge = null, int window = 10_000) =>
        dir => new JsonlAuditWriterOptions
        {
            DirectoryPath = dir,
            MaxEventBytes = Record,
            MaxFileBytes = maxFileBytes,
            MaxTotalBytes = maxTotalBytes,
            MaxFileAge = maxAge ?? TimeSpan.FromDays(30),
            RecentKeyWindow = window,
        };

    private static async Task WriteNumberedAsync(JsonlAuditWriter writer, int from, int count)
    {
        for (int i = from; i < from + count; i++)
        {
            AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(i), CancellationToken.None);
            Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason, $"event {i}");
        }
    }

    private static string LineText(int n) => System.Text.Encoding.UTF8.GetString(JsonlHarness.ExpectedLine(TestEvents.Numbered(n))).TrimEnd('\n');

    [TestMethod]
    public async Task AFileFillsToExactlyMaxFileBytes_AndTheNextLineStartsANewFile()
    {
        using JsonlHarness harness = JsonlHarness.Create(Limits(3L * Line, 100L * Line));

        await WriteNumberedAsync(harness.Writer, 0, 3);
        Assert.HasCount(1, harness.Files(), "three lines fill the first file exactly, and an exact fit does not rotate");
        Assert.HasCount(3 * Line, harness.Files()[0].Bytes);

        await WriteNumberedAsync(harness.Writer, 3, 1);
        IReadOnlyList<AuditFileView> files = harness.Files();
        Assert.HasCount(2, files, "one byte more than the limit starts a new file");
        Assert.HasCount(3 * Line, files[0].Bytes);
        Assert.HasCount(Line, files[1].Bytes);
        Assert.AreEqual(2, harness.Writer.GetStatistics().FilesCreated);
    }

    [TestMethod]
    public async Task OneByteLessThanThreeLines_RotatesAfterTwo()
    {
        using JsonlHarness harness = JsonlHarness.Create(Limits(3L * Line - 1, 100L * Line));

        await WriteNumberedAsync(harness.Writer, 0, 5);

        CollectionAssert.AreEqual(new[] { 2 * Line, 2 * Line, Line }, harness.Files().Select(f => f.Bytes.Length).ToArray());
    }

    [TestMethod]
    public async Task EachFileHoldsWholeLinesOnly_AndTheLinesAreInWriteOrderAcrossFiles()
    {
        using JsonlHarness harness = JsonlHarness.Create(Limits(4L * Line, 100L * Line));

        await WriteNumberedAsync(harness.Writer, 0, 21);

        IReadOnlyList<AuditFileView> files = harness.Files();
        Assert.HasCount(6, files);
        Assert.IsTrue(files.All(f => f.EndsComplete));
        CollectionAssert.AreEqual(Enumerable.Range(0, 21).Select(LineText).ToArray(), harness.AllLines().ToArray());
        Assert.IsTrue(files.All(f => f.Bytes.Length <= 4 * Line));
    }

    [TestMethod]
    public async Task AFileOfExactlyMaxEventBytesPlusOne_HoldsOneLine_AndEveryWriteRotates()
    {
        using JsonlHarness harness = JsonlHarness.Create(Limits(Line, 100L * Line));

        await WriteNumberedAsync(harness.Writer, 0, 4);

        Assert.HasCount(4, harness.Files());
        Assert.IsTrue(harness.Files().All(f => f.Bytes.Length == Line));
    }

    [TestMethod]
    public async Task TheQuotaDeletesTheOldestClosedFilesFirst_KeepsTotalAtOrUnderTheQuota_AndNeverDeletesTheCurrentFile()
    {
        // Three lines per file. A quota of nine lines leaves room for two closed files plus a current file filled to its maximum.
        using JsonlHarness harness = JsonlHarness.Create(Limits(3L * Line, 9L * Line));
        long quota = 9L * Line;

        for (int i = 0; i < 30; i++)
        {
            await WriteNumberedAsync(harness.Writer, i, 1);
            Assert.IsLessThanOrEqualTo(quota, harness.BytesOnDisk(), $"after write {i} the files on disk are within the quota");
            Assert.IsLessThanOrEqualTo(quota, harness.Writer.GetStatistics().TotalBytesOnDisk, "and so is the writer's own figure");
            Assert.IsTrue(harness.Files().Count >= 1 && harness.Files()[^1].Bytes.Length > 0, "the current file exists and holds the latest line");
        }

        IReadOnlyList<AuditFileView> files = harness.Files();
        Assert.IsLessThanOrEqualTo(3, files.Count, "two closed files and the current one");
        // What remains is the newest evidence, contiguous to the last event written, never a gap with older files kept.
        string[] lines = [.. harness.AllLines()];
        int firstKept = 30 - lines.Length;
        CollectionAssert.AreEqual(Enumerable.Range(firstKept, lines.Length).Select(LineText).ToArray(), lines);
        JsonlAuditWriterStatistics s = harness.Writer.GetStatistics();
        Assert.AreEqual(10, s.FilesCreated);
        Assert.AreEqual(10 - files.Count, s.QuotaDeletedFiles);
        Assert.AreEqual(s.QuotaDeletedFiles * 3L * Line, s.QuotaDeletedBytes);
        Assert.AreEqual(0, s.ExpiredFiles);
        Assert.AreEqual(30L * Line, s.AppendedBytes);
        Assert.AreEqual(s.AppendedBytes - s.QuotaDeletedBytes, harness.BytesOnDisk(), "bytes appended minus bytes deleted is what is on disk");
        Assert.IsFalse(s.IsDegraded, "deleting by quota is policy, not damage");
    }

    [TestMethod]
    public async Task AQuotaOfExactlyOneFile_DeletesEveryClosedFile_AndKeepsTheCurrentOne()
    {
        using JsonlHarness harness = JsonlHarness.Create(Limits(2L * Line, 2L * Line));

        await WriteNumberedAsync(harness.Writer, 0, 7);

        IReadOnlyList<AuditFileView> files = harness.Files();
        Assert.HasCount(1, files, "only the current file is left");
        CollectionAssert.AreEqual(new[] { LineText(6) }, harness.AllLines().ToArray());
        Assert.AreEqual(3, harness.Writer.GetStatistics().QuotaDeletedFiles);
        Assert.AreEqual(Line, harness.Writer.GetStatistics().CurrentFileBytes);
    }

    [TestMethod]
    public async Task TheQuotaCountsFilesFromEarlierRuns_AndTheFirstRotationAppliesIt()
    {
        long bytesBefore;
        using JsonlHarness harness = JsonlHarness.Create(Limits(2L * Line, 100L * Line));
        await WriteNumberedAsync(harness.Writer, 0, 8); // four files from the first writer
        Assert.HasCount(4, harness.Files());
        bytesBefore = harness.BytesOnDisk();

        // A restart with a quota that holds only one closed file plus the current one.
        JsonlAuditWriter second = harness.Restart(Limits(2L * Line, 4L * Line));
        Assert.AreEqual(bytesBefore, second.GetStatistics().TotalBytesOnDisk, "the writer counts the files already there");
        await WriteNumberedAsync(second, 100, 1);

        IReadOnlyList<AuditFileView> files = harness.Files();
        Assert.HasCount(2, files, "the newest earlier file and the new current file");
        CollectionAssert.AreEqual(new[] { LineText(6), LineText(7), LineText(100) }, harness.AllLines().ToArray());
        Assert.AreEqual(3, second.GetStatistics().QuotaDeletedFiles);
    }

    [TestMethod]
    public async Task AFileOlderThanMaxFileAge_IsExpiredAtTheNextRotation_ByItsLastWriteTime()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ManualClock clock = new(now);
        TimeSpan age = TimeSpan.FromHours(1);
        using JsonlHarness harness = JsonlHarness.Create(Limits(Line, 100L * Line, age), clock: clock);
        await WriteNumberedAsync(harness.Writer, 0, 1);
        string oldest = harness.Files()[0].Path;
        File.SetLastWriteTimeUtc(oldest, (now - age).UtcDateTime.AddTicks(-1)); // one tick older than allowed

        await WriteNumberedAsync(harness.Writer, 1, 1); // rotation: the first file is now closed and checked

        Assert.HasCount(1, harness.Files(), "the expired file is gone");
        Assert.IsFalse(File.Exists(oldest));
        JsonlAuditWriterStatistics s = harness.Writer.GetStatistics();
        Assert.AreEqual(1, s.ExpiredFiles);
        Assert.AreEqual(Line, s.ExpiredBytes);
        Assert.AreEqual(0, s.QuotaDeletedFiles);
        Assert.IsFalse(s.IsDegraded);
        Assert.AreEqual(Line, s.TotalBytesOnDisk);
    }

    [TestMethod]
    public async Task AFileExactlyMaxFileAgeOld_IsKept_OnlyOlderThanThatExpires()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        TimeSpan age = TimeSpan.FromHours(1);
        using JsonlHarness harness = JsonlHarness.Create(Limits(Line, 100L * Line, age), clock: new ManualClock(now));
        await WriteNumberedAsync(harness.Writer, 0, 1);
        File.SetLastWriteTimeUtc(harness.Files()[0].Path, (now - age).UtcDateTime);

        await WriteNumberedAsync(harness.Writer, 1, 1);

        Assert.HasCount(2, harness.Files(), "an age equal to the maximum is not older than it");
        Assert.AreEqual(0, harness.Writer.GetStatistics().ExpiredFiles);
    }

    [TestMethod]
    public async Task AMaxFileAgeOfTimeSpanMaxValue_NeverExpiresAFile()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using JsonlHarness harness = JsonlHarness.Create(Limits(Line, 100L * Line, TimeSpan.MaxValue), clock: new ManualClock(now));
        await WriteNumberedAsync(harness.Writer, 0, 1);
        File.SetLastWriteTimeUtc(harness.Files()[0].Path, new DateTime(1971, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        await WriteNumberedAsync(harness.Writer, 1, 1);

        Assert.HasCount(2, harness.Files());
        Assert.AreEqual(0, harness.Writer.GetStatistics().ExpiredFiles);
    }

    [TestMethod]
    public async Task TheNewCurrentFile_IsNeverExpired_EvenWhenTheWritersClockIsFarAheadOfTheFileSystem()
    {
        // A clock that disagrees with the file system (here a year ahead of the new file's real modification time) makes every
        // file look old. The file the writer has just opened for writing must still not be deleted under it.
        ManualClock clock = new(DateTimeOffset.UtcNow.AddDays(365));
        using JsonlHarness harness = JsonlHarness.Create(Limits(Line, 100L * Line, TimeSpan.FromHours(1)), clock: clock);

        await WriteNumberedAsync(harness.Writer, 0, 1);

        IReadOnlyList<AuditFileView> files = harness.Files();
        Assert.HasCount(1, files, "the current file is still there");
        Assert.HasCount(Line, files[0].Bytes);
        Assert.AreEqual(0, harness.Writer.GetStatistics().ExpiredFiles);
        await WriteNumberedAsync(harness.Writer, 1, 1); // the first file is closed now, and the second is the one that must survive
        Assert.IsNotEmpty(harness.Files());
        Assert.AreEqual(LineText(1), harness.AllLines()[^1], "the latest line is in a file that exists");
    }

    [TestMethod]
    public async Task ExpiryHappensOnRotationOnly_NoTimerAndNoCheckOnAnAppendThatDoesNotRotate()
    {
        // The clock is the real time at the start, so the files this test writes are fresh and only the one it ages is old.
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using JsonlHarness harness = JsonlHarness.Create(Limits(Line, 100L * Line, TimeSpan.FromHours(1)), clock: new ManualClock(now));
        await WriteNumberedAsync(harness.Writer, 0, 2); // two files
        string first = harness.Files()[0].Path;
        File.SetLastWriteTimeUtc(first, now.UtcDateTime.AddDays(-10)); // already expired, but nothing rotates
        await Task.Delay(50); // a timer, if there were one, would have its chance

        Assert.IsTrue(File.Exists(first), "nothing has rotated, so nothing expired");
        Assert.AreEqual(0, harness.Writer.GetStatistics().ExpiredFiles);
        await WriteNumberedAsync(harness.Writer, 2, 1); // rotation
        Assert.IsFalse(File.Exists(first));
        Assert.AreEqual(1, harness.Writer.GetStatistics().ExpiredFiles);
    }

    [TestMethod]
    public async Task TheCurrentFileIsNeverExpired_HoweverOldItsLastWrite()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using JsonlHarness harness = JsonlHarness.Create(Limits(Line, 100L * Line, TimeSpan.FromHours(1)), clock: new ManualClock(now));
        await WriteNumberedAsync(harness.Writer, 0, 1);
        File.SetLastWriteTimeUtc(harness.Files()[0].Path, now.UtcDateTime.AddDays(-400));

        await harness.Writer.WriteAsync(TestEvents.Numbered(0), CancellationToken.None); // a duplicate: no rotation

        Assert.HasCount(1, harness.Files());
        Assert.AreEqual(0, harness.Writer.GetStatistics().ExpiredFiles);
    }

    [TestMethod]
    public async Task ExpiryAndQuota_BothApplyOnOneRotation_AndAreCountedSeparately()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using JsonlHarness harness = JsonlHarness.Create(Limits(Line, 100L * Line, TimeSpan.FromHours(1)), clock: new ManualClock(now));
        await WriteNumberedAsync(harness.Writer, 0, 4); // four files, the last is current
        IReadOnlyList<AuditFileView> files = harness.Files();
        File.SetLastWriteTimeUtc(files[0].Path, now.UtcDateTime.AddDays(-2)); // expired by age

        // A restart whose quota holds the current file plus one closed file: of the three closed files that did not expire, two go by quota.
        JsonlAuditWriter second = harness.Restart(Limits(Line, 2L * Line, TimeSpan.FromHours(1)));
        await WriteNumberedAsync(second, 50, 1);

        JsonlAuditWriterStatistics s = second.GetStatistics();
        Assert.AreEqual(1, s.ExpiredFiles);
        Assert.AreEqual(Line, s.ExpiredBytes);
        Assert.AreEqual(2, s.QuotaDeletedFiles);
        Assert.AreEqual(2L * Line, s.QuotaDeletedBytes);
        CollectionAssert.AreEqual(new[] { LineText(3), LineText(50) }, harness.AllLines().ToArray(), "a quota of two lines holds one closed file besides the current one: the newest earlier file");
    }

    [TestMethod]
    public async Task FilesThatAreNotThisWritersAreNeverCountedOrDeleted()
    {
        using JsonlHarness harness = JsonlHarness.Create(Limits(Line, Line));
        string arabicIndic = "audit-\u0662\u0660\u0662\u0666\u0660\u0661\u0660\u0661T\u0660\u0660\u0660\u0660\u0660\u0660\u0660\u0660\u0660Z-\u0660\u0660\u0660\u0660\u0660\u0661.jsonl";
        string[] others = [arabicIndic, "audit-notes.jsonl", "audit-20260101T000000000Z-1.jsonl", "audit-20260101T000000000Z-000001.jsonl.bak", "other.jsonl", "audit-20260101T000000000Z-000001.txt", "AUDIT-20260101T000000000Z-000001.jsonl", "audit-copy-of-audit-20260101T000000000Z-000001.jsonl", "audit-20260101T000000000Z-000001.jsonl.old.jsonl"];
        foreach (string name in others)
        {
            File.WriteAllText(harness.Directory.Combine(name), "keep me");
            File.SetLastWriteTimeUtc(harness.Directory.Combine(name), DateTime.UtcNow.AddYears(-5));
        }

        JsonlAuditWriter writer = harness.Restart(Limits(Line, Line, TimeSpan.FromHours(1)));
        await WriteNumberedAsync(writer, 0, 5);

        foreach (string name in others)
        {
            Assert.AreEqual("keep me", File.ReadAllText(harness.Directory.Combine(name)), $"{name} is not an audit file this writer names");
        }

        Assert.AreEqual(0, writer.GetStatistics().IncompleteTailsFound, "and none of them is read as the newest audit file");
        Assert.AreEqual(Line, writer.GetStatistics().TotalBytesOnDisk);
    }

    [TestMethod]
    public async Task AnOpenFileDeletedUnderTheWriter_IsNotDetected_UntilTheNextRotation_AKnownLimit()
    {
        // shortcut: a deleted open file or directory is noticed at the next rotation, not on each write; upgrade if a host needs the
        // check (it costs a stat per write). This test records what happens so the documentation stays true.
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows will not delete a file that is open for writing.");
        }

        using JsonlHarness harness = JsonlHarness.Create(Limits(3L * Line, 100L * Line));
        await WriteNumberedAsync(harness.Writer, 0, 1);
        File.Delete(harness.Files().Single().Path);

        AuditReceipt receipt = await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status, "the write went into the unlinked file");
        Assert.IsEmpty(harness.Files(), "and there is no file for a reader to find");
    }

    [TestMethod]
    public async Task AFailedDeletion_IsCounted_SetsDegraded_AndNeverFailsTheAppend()
    {
        using FaultInjector faults = new();
        faults.FailDelete = _ => true;
        using JsonlHarness harness = JsonlHarness.Create(Limits(Line, 2L * Line), faults);

        await WriteNumberedAsync(harness.Writer, 0, 4); // every rotation after the second wants to delete one file

        JsonlAuditWriterStatistics s = harness.Writer.GetStatistics();
        Assert.IsTrue(s.IsDegraded, "a file that cannot be deleted leaves the directory over its quota: that is damage to report");
        Assert.IsGreaterThanOrEqualTo(1, s.DeletionFailures);
        Assert.AreEqual(0, s.QuotaDeletedFiles, "nothing was deleted, so nothing is counted as deleted");
        Assert.AreEqual(4, s.AppendedEvents, "every append was accepted");
        Assert.AreEqual(0, s.UnknownWrites + s.StorageUnavailableWrites);
        Assert.HasCount(4, harness.Files());
    }

    [TestMethod]
    public async Task TheQuotaPassStopsAtTheFirstFailedDeletion_SoANewerFileIsNeverDeletedWhileAnOlderOneRemains()
    {
        using FaultInjector faults = new();
        using JsonlHarness harness = JsonlHarness.Create(Limits(Line, 100L * Line), faults);
        await WriteNumberedAsync(harness.Writer, 0, 5); // five files
        string oldest = harness.Files()[0].Path;
        faults.FailDelete = path => path == oldest;

        // A restart with a tight quota wants to delete the four oldest. The oldest cannot go, so none of the others may.
        JsonlAuditWriter second = harness.Restart(Limits(Line, 2L * Line));
        await WriteNumberedAsync(second, 50, 1);

        Assert.IsTrue(File.Exists(oldest));
        Assert.HasCount(6, harness.Files(), "no newer file was deleted past the failure");
        JsonlAuditWriterStatistics s = second.GetStatistics();
        Assert.AreEqual(1, s.DeletionFailures);
        Assert.AreEqual(0, s.QuotaDeletedFiles);
        Assert.IsTrue(s.IsDegraded);
        Assert.AreEqual(harness.BytesOnDisk(), s.TotalBytesOnDisk, "the writer's figure counts the file it could not delete");
    }

    [TestMethod]
    public async Task AnAgeDeletionThatFailsForOneFile_DoesNotStopTheOthersExpiring()
    {
        using FaultInjector faults = new();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using JsonlHarness harness = JsonlHarness.Create(Limits(Line, 100L * Line, TimeSpan.FromHours(1)), faults, new ManualClock(now));
        await WriteNumberedAsync(harness.Writer, 0, 3);
        IReadOnlyList<AuditFileView> files = harness.Files();
        foreach (AuditFileView f in files)
        {
            File.SetLastWriteTimeUtc(f.Path, now.UtcDateTime.AddDays(-3));
        }

        string stuck = files[0].Path;
        faults.FailDelete = path => path == stuck;
        JsonlAuditWriter second = harness.Restart(Limits(Line, 100L * Line, TimeSpan.FromHours(1)));
        await WriteNumberedAsync(second, 50, 1);

        JsonlAuditWriterStatistics s = second.GetStatistics();
        Assert.AreEqual(2, s.ExpiredFiles, "the other two expired files went");
        Assert.AreEqual(1, s.DeletionFailures);
        Assert.IsTrue(File.Exists(stuck));
        Assert.IsTrue(s.IsDegraded);
    }

    [TestMethod]
    public async Task TheRetentionPassCannotListTheDirectory_IsCountedAndDegraded_ButTheAppendStillSucceeds()
    {
        if (!UnixModes.CanTestDeniedAccess)
        {
            Assert.Inconclusive("Needs Unix permissions and a process that does not bypass them.");
        }

        using JsonlHarness harness = JsonlHarness.Create(Limits(Line, 100L * Line));
        // Write and execute, no read: a file can be created in the directory but the directory cannot be listed.
        UnixModes.Set(harness.Path, UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        AuditReceipt receipt = await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        UnixModes.Set(harness.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status);
        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
        JsonlAuditWriterStatistics s = harness.Writer.GetStatistics();
        Assert.AreEqual(1, s.DeletionFailures);
        Assert.IsTrue(s.IsDegraded);
        Assert.HasCount(1, harness.AllLines());
    }
}
