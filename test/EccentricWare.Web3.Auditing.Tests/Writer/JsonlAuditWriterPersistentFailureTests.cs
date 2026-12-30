namespace EccentricWare.Web3.Auditing.Tests.Writer;

/// <summary>
/// A write that keeps failing. Each failed write abandons its file; an abandoned file that holds no byte is evidence of nothing, so
/// the writer removes it, and the number of files left behind is bounded. A file that holds any byte (a whole line, a partial line)
/// is never removed. The receipts stay truthful: UNKNOWN stays UNKNOWN.
/// </summary>
[TestClass]
public sealed class JsonlAuditWriterPersistentFailureTests
{
    private static readonly int Line = TestEvents.Numbered(0).GetCanonicalEncodedSize() + 1;

    private static JsonlHarness Create(FaultInjector faults) =>
        JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxFileBytes = 1_000_000, MaxTotalBytes = 100_000_000 }, faults);

    private static string[] AuditFiles(JsonlHarness harness) => Directory.GetFiles(harness.Path, "audit-*.jsonl");

    [TestMethod]
    public async Task APersistentWriteFailure_DoesNotCreateOneEmptyFilePerAttempt()
    {
        using FaultInjector faults = new();
        for (int i = 1; i <= 300; i++)
        {
            faults.FaultWrite(i, StreamFault.ThrowBeforeWrite);
        }

        using JsonlHarness harness = JsonlHarness.Create(faults: faults);
        for (int i = 0; i < 300; i++)
        {
            AuditReceipt r = await harness.Writer.WriteAsync(TestEvents.Numbered(i), CancellationToken.None);
            Assert.AreEqual(AuditReceiptStatus.Unknown, r.Status, "the receipt stays UNKNOWN: the writer cannot say FAILED once a write began");
            Assert.AreEqual(AuditReceiptReason.None, r.Reason);
        }

        int files = AuditFiles(harness).Length;
        Assert.IsLessThan(10, files, $"{files} files were left behind by 300 failed attempts");
        Assert.AreEqual(0, files, "no byte was written, so no file is evidence");
        JsonlAuditWriterStatistics s = harness.Writer.GetStatistics();
        Assert.AreEqual(300, s.UnknownWrites);
        Assert.AreEqual(300, s.FilesCreated, "FilesCreated counts the files the writer started, including the ones it removed empty");
        Assert.AreEqual(0, s.DeletionFailures);
        Assert.AreEqual(0, s.AppendedEvents);
        Assert.IsTrue(s.IsDegraded);
    }

    [TestMethod]
    public async Task APersistentFailure_NeverRemovesAFileThatHoldsALine_AndTheWriterRecoversWhenItEnds()
    {
        using FaultInjector faults = new();
        for (int i = 2; i <= 6; i++)
        {
            faults.FaultWrite(i, StreamFault.ThrowBeforeWrite);
        }

        using JsonlHarness harness = Create(faults);
        Assert.AreEqual(AuditReceiptReason.Retained, (await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None)).Reason);

        for (int i = 2; i <= 6; i++)
        {
            Assert.AreEqual(AuditReceiptStatus.Unknown, (await harness.Writer.WriteAsync(TestEvents.Numbered(i), CancellationToken.None)).Status);
        }

        IReadOnlyList<AuditFileView> files = harness.Files();
        Assert.HasCount(1, files, "the file that holds event 1 stays; the five empty ones are gone");
        Assert.IsTrue(JsonlHarness.ExpectedLine(TestEvents.Numbered(1)).AsSpan().SequenceEqual(files[0].Bytes));

        Assert.AreEqual(AuditReceiptReason.Retained, (await harness.Writer.WriteAsync(TestEvents.Numbered(7), CancellationToken.None)).Reason);
        Assert.HasCount(2, harness.Files());
        CollectionAssert.AreEqual(
            new[] { JsonlHarness.ExpectedLine(TestEvents.Numbered(1)), JsonlHarness.ExpectedLine(TestEvents.Numbered(7)) },
            harness.Files().Select(f => f.Bytes).ToArray());
        Assert.AreEqual(6, harness.Writer.GetStatistics().FilesCreated, "event 1's file, four files that were abandoned empty and removed, and the file of event 7");
    }

    [TestMethod]
    public async Task APartialLineInAFreshFile_IsKept_SoTheTornTailIsNotHidden_AndIsReportedAtTheNextStart()
    {
        using FaultInjector faults = new();
        faults.FaultWrite(1, StreamFault.PartialWriteThenThrow);
        faults.FaultWrite(2, StreamFault.ThrowBeforeWrite);
        using JsonlHarness harness = Create(faults);

        Assert.AreEqual(AuditReceiptStatus.Unknown, (await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None)).Status);
        Assert.AreEqual(AuditReceiptStatus.Unknown, (await harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None)).Status);

        byte[] expectedPartial = JsonlHarness.ExpectedLine(TestEvents.Numbered(1))[..(Line / 2)];
        AuditFileView only = harness.Files().Single();
        Assert.IsTrue(expectedPartial.AsSpan().SequenceEqual(only.Bytes), "the half line is still there, and it was the first file; the second attempt's empty file is gone");
        Assert.IsFalse(only.EndsComplete);

        JsonlAuditWriter second = harness.Restart();
        Assert.AreEqual(1, second.GetStatistics().IncompleteTailsFound, "the torn tail is still reported at the next start");
        Assert.IsTrue(second.GetStatistics().IsDegraded);
    }

    [TestMethod]
    public Task AFileThatReceivedTheWholeLineBeforeTheWriteFailed_IsKept() => AssertFileWithTheLineIsKeptAsync(StreamFault.FullWriteThenThrow);

    [TestMethod]
    public Task AFileWhoseLineReachedItWhenTheFailedFlushWasFollowedByTheClose_IsKept() => AssertFileWithTheLineIsKeptAsync(StreamFault.ThrowOnFlush);

    private static async Task AssertFileWithTheLineIsKeptAsync(StreamFault fault)
    {
        using FaultInjector faults = new();
        faults.FaultWrite(1, fault);
        using JsonlHarness harness = Create(faults);

        AuditReceipt receipt = await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Unknown, receipt.Status);
        Assert.IsTrue(JsonlHarness.ExpectedLine(TestEvents.Numbered(1)).AsSpan().SequenceEqual(harness.Files().Single().Bytes), "the line may be the only copy of the event, so the file stays");
    }

    // A deletion that fails, and the first `failures` writes.
    private static FaultInjector NothingDeletes(int failures)
    {
        FaultInjector faults = new() { FailDelete = _ => true };
        for (int i = 1; i <= failures; i++)
        {
            faults.FaultWrite(i, StreamFault.ThrowBeforeWrite);
        }

        return faults;
    }

    [TestMethod]
    public async Task WhileDeletionFails_TheEmptyFileIsWrittenToAgain_SoThereIsOneHoweverManyWritesFail()
    {
        using FaultInjector faults = NothingDeletes(failures: 300);
        using JsonlHarness harness = Create(faults);
        for (int i = 1; i <= 300; i++)
        {
            Assert.AreEqual(AuditReceiptStatus.Unknown, (await harness.Writer.WriteAsync(TestEvents.Numbered(i), CancellationToken.None)).Status);
        }

        string only = Assert.ContainsSingle(AuditFiles(harness));
        Assert.AreEqual(0, new FileInfo(only).Length);
        JsonlAuditWriterStatistics s = harness.Writer.GetStatistics();
        Assert.AreEqual((300L, 300L, 1L), (s.UnknownWrites, s.DeletionFailures, s.FilesCreated), "each failed attempt tried the deletion, and one file was created");
        Assert.IsTrue(s.IsDegraded);
    }

    [TestMethod]
    public async Task TheFileThatCouldNotBeDeleted_TakesTheNextLines_UnderItsName()
    {
        using FaultInjector faults = NothingDeletes(failures: 2);
        using JsonlHarness harness = Create(faults);
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        await harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);
        string left = Assert.ContainsSingle(AuditFiles(harness));
        // A file another program adds is counted only if the directory is listed again.
        File.WriteAllBytes(harness.Directory.Combine("audit-99990101T000000000Z-000000.jsonl"), new byte[5]);

        Assert.AreEqual(AuditReceiptReason.Retained, (await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None)).Reason);
        Assert.AreEqual(AuditReceiptReason.Retained, (await harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None)).Reason);

        CollectionAssert.AreEqual(
            (byte[])[.. JsonlHarness.ExpectedLine(TestEvents.Numbered(1)), .. JsonlHarness.ExpectedLine(TestEvents.Numbered(2))],
            JsonlHarness.ReadShared(left));
        JsonlAuditWriterStatistics s = harness.Writer.GetStatistics();
        Assert.AreEqual((0L, 1L), (s.OpenFilesChanged, s.FilesCreated));
        Assert.AreEqual(2L * Line, s.CurrentFileBytes);
        Assert.AreEqual(2L * Line, s.TotalBytesOnDisk, "nothing but its lines changed, so the directory was not listed again");
    }

    [TestMethod]
    public async Task APartialLineInTheFileWrittenToAgain_IsKept_AndTheNextWriteStartsANewFile()
    {
        using FaultInjector faults = NothingDeletes(failures: 1);
        faults.FaultWrite(2, StreamFault.PartialWriteThenThrow);
        using JsonlHarness harness = Create(faults);
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        await harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);

        await harness.Writer.WriteAsync(TestEvents.Numbered(3), CancellationToken.None);

        IReadOnlyList<AuditFileView> files = harness.Files();
        Assert.HasCount(2, files);
        CollectionAssert.AreEqual(JsonlHarness.ExpectedLine(TestEvents.Numbered(2))[..(Line / 2)], files[0].Bytes);
        CollectionAssert.AreEqual(JsonlHarness.ExpectedLine(TestEvents.Numbered(3)), files[1].Bytes);
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow("removed")]
    [DataRow("given bytes")]
    [DataRow("replaced by a link")]
    [DataRow("replaced by a pipe")]
    [DataRow("made readable by its group")]
    public async Task AFileLeftBehindThatIsNoLongerAsItWasLeft_IsNotWrittenTo(string change)
    {
        if (OperatingSystem.IsWindows() && (change.StartsWith("replaced", StringComparison.Ordinal) || change.StartsWith("made", StringComparison.Ordinal)))
        {
            Assert.Inconclusive("Needs Unix links, pipes and modes.");
        }

        using TempDirectory elsewhere = new(); // declared first, so it outlives the link that leads into it
        using FaultInjector faults = NothingDeletes(failures: 1);
        using JsonlHarness harness = Create(faults);
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        string left = Assert.ContainsSingle(AuditFiles(harness));
        string target = elsewhere.Combine("target");
        switch (change)
        {
            case "removed":
                File.Delete(left);
                break;
            case "given bytes":
                File.WriteAllText(left, "another program's");
                break;
            case "made readable by its group":
                UnixModes.Set(left, UnixModes.OwnerReadWrite | UnixFileMode.GroupRead);
                break;
            case "replaced by a link":
                File.WriteAllBytes(target, []);
                File.Delete(left);
                File.CreateSymbolicLink(left, target);
                break;
            default:
                File.Delete(left);
                using (System.Diagnostics.Process mkfifo = System.Diagnostics.Process.Start("mkfifo", [left]))
                {
                    await mkfifo.WaitForExitAsync();
                    Assert.AreEqual(0, mkfifo.ExitCode);
                }

                break;
        }

        AuditReceipt receipt = await harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);

        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
        Assert.AreEqual(2, harness.Writer.GetStatistics().FilesCreated, "a new file took the line");
        string current = faults.OpenedPaths[^1];
        Assert.AreNotEqual(left, current);
        CollectionAssert.AreEqual(JsonlHarness.ExpectedLine(TestEvents.Numbered(2)), JsonlHarness.ReadShared(current));
        if (change == "given bytes")
        {
            Assert.AreEqual("another program's", File.ReadAllText(left), "not one byte of it was overwritten");
        }
        else if (change == "replaced by a link")
        {
            Assert.AreEqual(0, new FileInfo(target).Length, "nothing was written through the link");
        }
        else if (change == "made readable by its group")
        {
            Assert.AreEqual(0, new FileInfo(left).Length, "no line went into a file that others may read");
        }
    }

    // Some mounts give every file one mode, whatever mode it is created with (CIFS does). That mode is then the writer's own.
    [TestMethod]
    public async Task WhereEveryNewFileHasAWiderMode_TheEmptyFileIsStillWrittenToAgain()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Needs Unix modes.");
        }

        using FaultInjector faults = NothingDeletes(failures: 3);
        faults.NewFileMode = UnixModes.OwnerReadWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        using JsonlHarness harness = Create(faults);
        for (int i = 1; i <= 4; i++)
        {
            await harness.Writer.WriteAsync(TestEvents.Numbered(i), CancellationToken.None);
        }

        Assert.ContainsSingle(AuditFiles(harness));
        Assert.AreEqual(1, harness.Writer.GetStatistics().FilesCreated);
    }

    [TestMethod]
    public async Task WhenNoFileCanBeOpened_TheOneLeftBehindIsStillTriedNextTime()
    {
        using FaultInjector faults = NothingDeletes(failures: 1);
        using JsonlHarness harness = Create(faults);
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        string left = Assert.ContainsSingle(AuditFiles(harness));
        faults.FailNextOpens(2); // the file left behind, and a new one

        AuditReceipt refused = await harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);
        AuditReceipt retained = await harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable), (refused.Status, refused.Reason));
        Assert.AreEqual(AuditReceiptReason.Retained, retained.Reason);
        Assert.AreEqual(left, Assert.ContainsSingle(AuditFiles(harness)));
    }

    [TestMethod]
    public async Task AnEmptyFileThatCouldNotBeRemoved_IsExpiredByAgeLikeAnyOtherFile_AfterARestartOnceDeletionWorks()
    {
        using FaultInjector faults = NothingDeletes(failures: 1);
        using JsonlHarness harness = Create(faults);
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        string empty = Assert.ContainsSingle(AuditFiles(harness));
        Assert.AreEqual(0, new FileInfo(empty).Length, "precondition: the file holds no byte");

        faults.FailDelete = null;
        harness.Clock.Advance(TimeSpan.FromDays(JsonlAuditWriterOptions.DefaultMaxFileAgeDays + 1));
        JsonlAuditWriter second = harness.Restart(); // a new writer writes to no file of an earlier run
        await second.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);

        Assert.IsFalse(File.Exists(empty));
        Assert.AreEqual(1, second.GetStatistics().ExpiredFiles);
        Assert.AreEqual(0, second.GetStatistics().ExpiredBytes);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AnAbandonedFileWhoseLengthCannotBeRead_IsNotDeleted_BecauseItCannotBeSaidToBeEmpty()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows will not delete a file the writer holds open, so the length read cannot be made to fail this way there.");
        }

        // The length read fails with a FileNotFoundException when the file has vanished between the failed write and the close. A
        // directory permission change would also do it, but it does not stop a root user, so the test removes the file instead: a
        // failure of that read must leave the file alone, and the writer must not attempt a deletion on a length it did not read.
        using FaultInjector faults = new();
        using ManualResetEventSlim gate = new(false);
        faults.WriteGate = gate;
        faults.FaultWrite(1, StreamFault.ThrowBeforeWrite);
        using JsonlHarness harness = Create(faults);

        Task<AuditReceipt> write = Task.Run(() => harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None).AsTask());
        try
        {
            Assert.IsTrue(await faults.WriteEntered.WaitAsync(TimeSpan.FromSeconds(20)), "the write never reached the file");
            File.Delete(Assert.ContainsSingle(AuditFiles(harness)));
        }
        finally
        {
            gate.Set();
        }

        AuditReceipt receipt = await write;

        Assert.AreEqual(AuditReceiptStatus.Unknown, receipt.Status);
        Assert.IsEmpty(faults.DeleteAttempts, "the length could not be read, so no deletion was attempted");
        Assert.AreEqual(0, harness.Writer.GetStatistics().DeletionFailures);
        Assert.IsTrue(harness.Writer.GetStatistics().IsDegraded);
    }

    [TestMethod]
    public async Task ADeletionThatFailedInAPass_IsRetriedAtTheNextRotation_EvenAfterAnEmptyAbandonedFile()
    {
        // The flag "the closed files are as the last pass left them" must stay false after a pass that failed part way: removing an
        // empty abandoned file afterwards changes nothing about the closed files, so it cannot make the failed pass count as complete.
        using FaultInjector faults = new();
        faults.FaultWrite(3, StreamFault.ThrowBeforeWrite);
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxEventBytes = Line - 1, MaxFileBytes = Line, MaxTotalBytes = Line }, faults);
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        string first = harness.Files()[0].Path;
        faults.FailDelete = path => path == first;

        await harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None); // the quota pass tries to delete the first file and fails
        AuditReceipt failed = await harness.Writer.WriteAsync(TestEvents.Numbered(3), CancellationToken.None); // tries again, then its write fails and the empty file is removed
        Assert.AreEqual(AuditReceiptStatus.Unknown, failed.Status);
        Assert.AreEqual(2, faults.DeleteAttempts.Count(p => p == first), "precondition: two passes, both failed");

        await harness.Writer.WriteAsync(TestEvents.Numbered(4), CancellationToken.None);

        Assert.AreEqual(3, faults.DeleteAttempts.Count(p => p == first), "the pass is not treated as complete, so the next rotation tries the deletion again");
    }

    [TestMethod]
    public async Task TheCurrentFileBytes_AreZeroAfterAFailureAbandonsAFileThatAlreadyHeldALine()
    {
        using FaultInjector faults = new();
        faults.FaultWrite(2, StreamFault.ThrowBeforeWrite);
        using JsonlHarness harness = Create(faults);
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        Assert.AreEqual(Line, harness.Writer.GetStatistics().CurrentFileBytes, "precondition: the file holds a line");

        AuditReceipt receipt = await harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Unknown, receipt.Status);
        JsonlAuditWriterStatistics s = harness.Writer.GetStatistics();
        Assert.AreEqual(0, s.CurrentFileBytes, "the file was abandoned, so no file is open");
        Assert.AreEqual(Line, s.TotalBytesOnDisk, "and the abandoned file's line is still counted on disk");
        Assert.HasCount(1, harness.Files());
    }

    [TestMethod]
    public async Task ARotationAfterAnAbandonedEmptyFile_DoesNotListTheDirectoryAgain_ButOneAfterAFileWithDataDoes()
    {
        using FaultInjector faults = new();
        for (int i = 1; i <= 2; i++)
        {
            faults.FaultWrite(i, StreamFault.ThrowBeforeWrite);
        }

        using JsonlHarness harness = Create(faults);
        string planted = harness.Directory.Combine("audit-20200101T000000000Z-000000.jsonl");

        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None); // the first rotation lists the directory
        Assert.AreEqual(0, harness.Writer.GetStatistics().TotalBytesOnDisk);
        File.WriteAllBytes(planted, new byte[5]); // another program adds a file the writer would count if it listed again
        await harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None); // the file before it was empty and removed

        Assert.AreEqual(0, harness.Writer.GetStatistics().TotalBytesOnDisk, "the directory is as the last listing left it, so it was not listed again");
        Assert.AreEqual(0, harness.Writer.GetStatistics().DeletionFailures);
        Assert.IsTrue(File.Exists(planted), "and nothing the writer did touched it");

        // A rotation after a file that held data does list the directory.
        Assert.AreEqual(AuditReceiptReason.Retained, (await harness.Writer.WriteAsync(TestEvents.Numbered(3), CancellationToken.None)).Reason);
        Assert.AreEqual(Line, harness.Writer.GetStatistics().TotalBytesOnDisk, "the third write's file was opened without a listing, and holds one line");
        faults.FaultWrite(4, StreamFault.ThrowBeforeWrite);
        await harness.Writer.WriteAsync(TestEvents.Numbered(4), CancellationToken.None); // abandons the file that holds event 3
        await harness.Writer.WriteAsync(TestEvents.Numbered(5), CancellationToken.None); // rotates after a file with data: lists
        Assert.AreEqual((2 * Line) + 5, harness.Writer.GetStatistics().TotalBytesOnDisk, "now the planted file is counted too");
    }

    [TestMethod]
    public async Task AFileThatExpiresWhileEveryWriteFailsWithNothingWritten_IsDeletedAtTheNextRotation()
    {
        using FaultInjector faults = new();
        for (int i = 2; i <= 4; i++)
        {
            faults.FaultWrite(i, StreamFault.ThrowBeforeWrite);
        }

        using JsonlHarness harness = Create(faults);
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        string first = harness.Files().Single().Path;
        await harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None); // abandons the file that holds event 1
        await harness.Writer.WriteAsync(TestEvents.Numbered(3), CancellationToken.None); // lists the directory, then leaves no file
        Assert.IsTrue(File.Exists(first), "precondition: the file has not expired yet");

        harness.Clock.Advance(TimeSpan.FromDays(JsonlAuditWriterOptions.DefaultMaxFileAgeDays + 1));
        AuditReceipt receipt = await harness.Writer.WriteAsync(TestEvents.Numbered(4), CancellationToken.None); // fails like the others

        Assert.AreEqual(AuditReceiptStatus.Unknown, receipt.Status);
        Assert.IsFalse(File.Exists(first), "expiry depends on the time, so it is applied although no write since added anything");
        JsonlAuditWriterStatistics s = harness.Writer.GetStatistics();
        Assert.AreEqual(1, s.ExpiredFiles);
        Assert.AreEqual(Line, s.ExpiredBytes);
        Assert.AreEqual(0, s.TotalBytesOnDisk);
    }

    [TestMethod]
    public async Task ARotationAfterAnAbandonedEmptyFile_ListsTheDirectoryOnlyOnceAKeptFileIsOlderThanMaxFileAge()
    {
        using FaultInjector faults = new();
        for (int i = 2; i <= 5; i++)
        {
            faults.FaultWrite(i, StreamFault.ThrowBeforeWrite);
        }

        using JsonlHarness harness = Create(faults);
        TimeSpan maxAge = TimeSpan.FromDays(JsonlAuditWriterOptions.DefaultMaxFileAgeDays);
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        string first = harness.Files().Single().Path;
        await harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None); // abandons the file that holds event 1
        File.SetLastWriteTimeUtc(first, harness.Clock.GetUtcNow().UtcDateTime);
        await harness.Writer.WriteAsync(TestEvents.Numbered(3), CancellationToken.None); // the last listing: event 1's file is new

        // A file another program adds is counted only if the directory is listed again.
        File.WriteAllBytes(harness.Directory.Combine("audit-99990101T000000000Z-000000.jsonl"), new byte[5]);
        harness.Clock.Advance(maxAge);
        await harness.Writer.WriteAsync(TestEvents.Numbered(4), CancellationToken.None);

        Assert.IsTrue(File.Exists(first), "a file exactly MaxFileAge old is kept");
        Assert.AreEqual(Line, harness.Writer.GetStatistics().TotalBytesOnDisk, "nothing was due, so the directory was not listed again");

        harness.Clock.Advance(TimeSpan.FromTicks(1));
        await harness.Writer.WriteAsync(TestEvents.Numbered(5), CancellationToken.None);

        Assert.IsFalse(File.Exists(first), "one tick past MaxFileAge the file is due");
        Assert.AreEqual(5, harness.Writer.GetStatistics().TotalBytesOnDisk, "the pass listed the directory and found the added file");
    }

    [TestMethod]
    public async Task TheDueTimeIsThatOfTheOldestKeptFileByWriteTime_NotOfTheFirstOrLastByName()
    {
        using FaultInjector faults = new();
        faults.FaultWrite(4, StreamFault.ThrowBeforeWrite);
        faults.FaultWrite(5, StreamFault.ThrowBeforeWrite);
        using JsonlHarness harness = JsonlHarness.Create(
            dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxEventBytes = Line - 1, MaxFileBytes = Line, MaxTotalBytes = 100 * Line, MaxFileAge = TimeSpan.FromHours(1) },
            faults);
        for (int i = 1; i <= 3; i++)
        {
            await harness.Writer.WriteAsync(TestEvents.Numbered(i), CancellationToken.None);
        }

        string[] files = [.. harness.Files().Select(f => f.Path)];
        Assert.HasCount(3, files, "precondition: one file for each event");
        DateTime now = harness.Clock.GetUtcNow().UtcDateTime;
        File.SetLastWriteTimeUtc(files[0], now - TimeSpan.FromMinutes(10));
        File.SetLastWriteTimeUtc(files[1], now - TimeSpan.FromMinutes(50));
        File.SetLastWriteTimeUtc(files[2], now - TimeSpan.FromMinutes(20));
        await harness.Writer.WriteAsync(TestEvents.Numbered(4), CancellationToken.None); // the last listing: all three are kept

        harness.Clock.Advance(TimeSpan.FromMinutes(11)); // only the middle one by name is past its hour
        await harness.Writer.WriteAsync(TestEvents.Numbered(5), CancellationToken.None);

        CollectionAssert.AreEqual(new[] { files[0], files[2] }, harness.Files().Select(f => f.Path).ToArray());
        Assert.AreEqual(1, harness.Writer.GetStatistics().ExpiredFiles);
    }

    [TestMethod]
    public async Task AFileTheQuotaDeleted_DoesNotMakeALaterRotationListTheDirectoryForItsAge()
    {
        using FaultInjector faults = new();
        faults.FaultWrite(3, StreamFault.ThrowBeforeWrite);
        faults.FaultWrite(4, StreamFault.ThrowBeforeWrite);
        using JsonlHarness harness = JsonlHarness.Create(
            dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxEventBytes = Line - 1, MaxFileBytes = Line, MaxTotalBytes = 2 * Line, MaxFileAge = TimeSpan.FromHours(1) },
            faults);
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        string first = harness.Files().Single().Path;
        await harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);
        File.SetLastWriteTimeUtc(first, harness.Clock.GetUtcNow().UtcDateTime - TimeSpan.FromMinutes(50));
        await harness.Writer.WriteAsync(TestEvents.Numbered(3), CancellationToken.None); // the quota deletes the first file
        Assert.IsFalse(File.Exists(first), "precondition: the quota deleted it, at 50 of its 60 minutes");

        File.WriteAllBytes(harness.Directory.Combine("audit-99990101T000000000Z-000000.jsonl"), new byte[5]);
        harness.Clock.Advance(TimeSpan.FromMinutes(20)); // past the deleted file's age limit, not past the kept one's
        await harness.Writer.WriteAsync(TestEvents.Numbered(4), CancellationToken.None);

        Assert.AreEqual(Line, harness.Writer.GetStatistics().TotalBytesOnDisk, "no file that is still there is due, so the directory was not listed again");
    }

    [TestMethod]
    public async Task ARotationAfterAFileThatOnlyHeldAPartialLine_ListsTheDirectory_SoTheKeptBytesAreCounted()
    {
        using FaultInjector faults = new();
        faults.FaultWrite(1, StreamFault.PartialWriteThenThrow);
        using JsonlHarness harness = Create(faults);
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None); // the file holds half a line, and no append ever succeeded in it

        AuditReceipt next = await harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);

        Assert.AreEqual(AuditReceiptReason.Retained, next.Reason);
        Assert.AreEqual(Line / 2 + Line, harness.Writer.GetStatistics().TotalBytesOnDisk, "the rotation listed the directory and counted the partial file it keeps");
    }
}
