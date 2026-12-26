namespace EccentricWare.Web3.Auditing.Tests.Writer;

/// <summary>
/// What the writer says when storage misbehaves. FAILED / StorageUnavailable only when nothing was written (a file could not be
/// opened); UNKNOWN for any failure during or after the write call; the file is then abandoned, the writer degraded, and the next
/// write starts a new file. Never COMMITTED. The write failures are injected through <see cref="FaultInjector"/>, because a real
/// file system cannot fail a write on demand.
/// </summary>
[TestClass]
public sealed class JsonlAuditWriterFailureTests
{
    private static JsonlHarness Create(FaultInjector faults, long maxFileBytes = 1_000_000) =>
        JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxFileBytes = maxFileBytes, MaxTotalBytes = maxFileBytes * 100 }, faults);

    private static void AssertNothingStored(AuditReceipt receipt, AuditReceiptReason reason)
    {
        Assert.AreEqual(AuditReceiptStatus.Failed, receipt.Status);
        Assert.AreEqual(reason, receipt.Reason);
    }

    // ---- FAILED / StorageUnavailable ----

    [TestMethod]
    public async Task AFileThatCannotBeOpened_IsFailedAsStorageUnavailable_WithNothingWrittenAndNoFileLeftBehind()
    {
        using FaultInjector faults = new();
        faults.FailNextOpens(1);
        using JsonlHarness harness = Create(faults);

        AuditReceipt receipt = await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        AssertNothingStored(receipt, AuditReceiptReason.StorageUnavailable);
        Assert.IsEmpty(harness.Files());
        Assert.AreEqual(0, faults.Writes, "no write call was made");
        JsonlAuditWriterStatistics s = harness.Writer.GetStatistics();
        Assert.AreEqual(1, s.StorageUnavailableWrites);
        Assert.AreEqual(0, s.AppendedEvents);
        Assert.AreEqual(0, s.FilesCreated);
        Assert.AreEqual(0, s.UnknownWrites);
        Assert.IsFalse(s.IsDegraded, "nothing was written or damaged: the receipt and the counter say it, and the next write may succeed");
    }

    [TestMethod]
    public async Task AfterStorageUnavailable_TheNextWriteOfTheSameEventSucceeds_BecauseNothingEnteredTheWindow()
    {
        using FaultInjector faults = new();
        faults.FailNextOpens(1);
        using JsonlHarness harness = Create(faults);
        Web3AuditEvent entry = TestEvents.Numbered(1);
        await harness.Writer.WriteAsync(entry, CancellationToken.None);

        AuditReceipt retry = await harness.Writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Accepted, retry.Status);
        Assert.AreEqual(AuditReceiptReason.Retained, retry.Reason, "a retry after FAILED is a new write, not a duplicate");
        Assert.IsTrue(JsonlHarness.ExpectedLine(entry).AsSpan().SequenceEqual(harness.Files().Single().Bytes));
    }

    [TestMethod]
    public async Task ARotationThatCannotOpenTheNextFile_IsStorageUnavailable_TheOldFileIsClosedAndComplete()
    {
        using FaultInjector faults = new();
        int line = TestEvents.Numbered(0).GetCanonicalEncodedSize() + 1;
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxEventBytes = line - 1, MaxFileBytes = line, MaxTotalBytes = 100L * line }, faults);
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        faults.FailNextOpens(1);

        AuditReceipt failed = await harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);
        AuditReceipt recovered = await harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);

        AssertNothingStored(failed, AuditReceiptReason.StorageUnavailable);
        Assert.AreEqual(AuditReceiptReason.Retained, recovered.Reason);
        IReadOnlyList<AuditFileView> files = harness.Files();
        Assert.HasCount(2, files);
        Assert.IsTrue(files.All(f => f.EndsComplete));
        Assert.AreEqual(line, harness.Writer.GetStatistics().CurrentFileBytes, "the second file holds one line");
    }

    [TestMethod]
    public async Task ADirectoryRemovedUnderTheWriter_IsStorageUnavailable_ThenWorksAgainOnceItExists()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows will not delete a directory that holds an open file, so the failure cannot be produced this way there.");
        }

        using JsonlHarness harness = JsonlHarness.Create();
        Directory.Delete(harness.Path, recursive: true);

        AuditReceipt receipt = await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        AssertNothingStored(receipt, AuditReceiptReason.StorageUnavailable);
        Assert.AreEqual(1, harness.Writer.GetStatistics().StorageUnavailableWrites);
        Assert.IsFalse(Directory.Exists(harness.Path), "a write does not quietly recreate a directory someone removed");

        Directory.CreateDirectory(harness.Path);
        AuditReceipt again = await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        Assert.AreEqual(AuditReceiptStatus.Accepted, again.Status, "the failure was before any byte, so the same event can be written now");
    }

    // ---- UNKNOWN ----

    [TestMethod]
    public async Task AWriteThatThrowsBeforeAnyByte_IsUnknown_NotFailed_BecauseTheWriterCannotKnow()
    {
        using FaultInjector faults = new();
        faults.FaultWrite(1, StreamFault.ThrowBeforeWrite);
        using JsonlHarness harness = Create(faults);

        AuditReceipt receipt = await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Unknown, receipt.Status);
        Assert.AreEqual(AuditReceiptReason.None, receipt.Reason);
        JsonlAuditWriterStatistics s = harness.Writer.GetStatistics();
        Assert.AreEqual(1, s.UnknownWrites);
        Assert.AreEqual(0, s.AppendedEvents);
        Assert.IsTrue(s.IsDegraded);
        Assert.AreEqual(0, s.CurrentFileBytes, "the file was abandoned");
    }

    [TestMethod]
    public async Task APartialWrite_LeavesAnIncompleteLineAtTheEndOfAClosedFile_AndTheNextWriteStartsANewFile()
    {
        using FaultInjector faults = new();
        faults.FaultWrite(2, StreamFault.PartialWriteThenThrow);
        using JsonlHarness harness = Create(faults);
        Web3AuditEvent good = TestEvents.Numbered(1);
        Web3AuditEvent partial = TestEvents.Numbered(2);
        Web3AuditEvent next = TestEvents.Numbered(3);

        AuditReceipt first = await harness.Writer.WriteAsync(good, CancellationToken.None);
        AuditReceipt second = await harness.Writer.WriteAsync(partial, CancellationToken.None);
        AuditReceipt third = await harness.Writer.WriteAsync(next, CancellationToken.None);

        Assert.AreEqual(AuditReceiptReason.Retained, first.Reason);
        Assert.AreEqual(AuditReceiptStatus.Unknown, second.Status);
        Assert.AreEqual(AuditReceiptReason.Retained, third.Reason);
        IReadOnlyList<AuditFileView> files = harness.Files();
        Assert.HasCount(2, files, "the write after the failure went to a new file");
        byte[] goodLine = JsonlHarness.ExpectedLine(good);
        byte[] partialLine = JsonlHarness.ExpectedLine(partial);
        byte[] expectedFirstFile = [.. goodLine, .. partialLine[..(partialLine.Length / 2)]];
        Assert.IsTrue(expectedFirstFile.AsSpan().SequenceEqual(files[0].Bytes), "the first file ends with half a line of the failed write");
        Assert.IsFalse(files[0].EndsComplete);
        Assert.IsTrue(JsonlHarness.ExpectedLine(next).AsSpan().SequenceEqual(files[1].Bytes), "and the next line is whole, in the next file, never glued to the partial one");
        Assert.IsTrue(harness.Writer.GetStatistics().IsDegraded);
        Assert.AreEqual(2, harness.Writer.GetStatistics().FilesCreated, "the abandoned file and the next file");
    }

    [TestMethod]
    public async Task AFailureAfterTheWholeLineWasWritten_IsStillUnknown_AndARetryWritesItAgainInTheNextFile()
    {
        using FaultInjector faults = new();
        faults.FaultWrite(1, StreamFault.FullWriteThenThrow);
        using JsonlHarness harness = Create(faults);
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt unknown = await harness.Writer.WriteAsync(entry, CancellationToken.None);
        AuditReceipt retry = await harness.Writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Unknown, unknown.Status);
        Assert.AreEqual(AuditReceiptReason.Retained, retry.Reason, "the key did not enter the window: the writer does not know the first attempt landed");
        Assert.HasCount(2, harness.AllLines());
        Assert.AreEqual(harness.AllLines()[0], harness.AllLines()[1], "the file holds the event twice, and a reader collapses it by key");
    }

    [TestMethod]
    public async Task AFlushThatFails_IsUnknown_AndTheBufferedLineStillReachesTheFileWhenItIsClosed()
    {
        using FaultInjector faults = new();
        faults.FaultWrite(1, StreamFault.ThrowOnFlush);
        using JsonlHarness harness = Create(faults);
        Web3AuditEvent entry = TestEvents.Numbered(1);

        AuditReceipt receipt = await harness.Writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Unknown, receipt.Status, "ACCEPTED is promised only once the line is flushed to the operating system");
        Assert.AreEqual(1, faults.Flushes);
        Assert.IsTrue(JsonlHarness.ExpectedLine(entry).AsSpan().SequenceEqual(harness.Files().Single().Bytes), "the line is complete in the file even though the writer said UNKNOWN");
        Assert.IsTrue(harness.Writer.GetStatistics().IsDegraded);
    }

    [TestMethod]
    public async Task AnUnknownWrite_IsNeverCommitted_AndTheWriterRecoversOnTheNextFile()
    {
        using FaultInjector faults = new();
        faults.FaultWrite(1, StreamFault.ThrowBeforeWrite);
        using JsonlHarness harness = Create(faults);

        AuditReceipt unknown = await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        AuditReceipt ok = await harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);

        Assert.AreNotEqual(AuditReceiptStatus.Committed, unknown.Status);
        Assert.AreNotEqual(AuditReceiptStatus.Committed, ok.Status);
        Assert.AreEqual(AuditReceiptStatus.Accepted, ok.Status);
        Assert.IsTrue(harness.Writer.GetStatistics().IsDegraded, "degraded is sticky: a later success does not make the files whole again");
        Assert.AreEqual(2, faults.Opens, "one file was abandoned and a second opened");
    }

    [TestMethod]
    public async Task AWriteThatFailsDuringTheWriteDoesNotCountAsAppended_NorChangeTheByteCounters()
    {
        using FaultInjector faults = new();
        faults.FaultWrite(2, StreamFault.FullWriteThenThrow);
        using JsonlHarness harness = Create(faults);
        int line = TestEvents.Numbered(0).GetCanonicalEncodedSize() + 1;
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        await harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);

        JsonlAuditWriterStatistics s = harness.Writer.GetStatistics();
        Assert.AreEqual(1, s.AppendedEvents);
        Assert.AreEqual(line, s.AppendedBytes);
        Assert.AreEqual(line, s.TotalBytesOnDisk, "the figure counts only what the writer knows it wrote, and is corrected at the next rotation");
        Assert.AreEqual(1, s.UnknownWrites);
    }

    // ---- closing ----

    [TestMethod]
    public async Task ACloseThatFailsAtRotation_IsReportedAsDegraded_ButTheAppendStillSucceeds()
    {
        using FaultInjector faults = new();
        int line = TestEvents.Numbered(0).GetCanonicalEncodedSize() + 1;
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxEventBytes = line - 1, MaxFileBytes = line, MaxTotalBytes = 100L * line }, faults);
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        faults.ThrowOnDispose = true;

        AuditReceipt receipt = await harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status);
        Assert.IsTrue(harness.Writer.GetStatistics().IsDegraded);
        faults.ThrowOnDispose = false;
    }

    [TestMethod]
    public async Task Dispose_NeverThrows_EvenWhenTheFileCannotBeClosed()
    {
        using FaultInjector faults = new();
        using JsonlHarness harness = Create(faults);
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        faults.ThrowOnDispose = true;

        harness.Writer.Dispose();

        Assert.IsTrue(harness.Writer.GetStatistics().IsDegraded);
        faults.ThrowOnDispose = false;
    }

    // ---- disposal ----

    [TestMethod]
    public async Task AfterDispose_WriteAsyncThrowsObjectDisposedException_AndDisposeIsIdempotent()
    {
        using JsonlHarness harness = JsonlHarness.Create();
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        harness.Writer.Dispose();
        harness.Writer.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None).AsTask());
        Assert.ThrowsExactly<ObjectDisposedException>(() => harness.Writer.WriteAsync(TestEvents.Numbered(1), new CancellationToken(true)).AsTask(), "even a write that would be cancelled or a duplicate");
        Assert.AreEqual(0, harness.Writer.InFlightWrites);
        Assert.HasCount(1, harness.AllLines());
    }

    [TestMethod]
    public async Task StatisticsRemainAvailableAfterDispose()
    {
        using JsonlHarness harness = JsonlHarness.Create();
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        harness.Writer.Dispose();

        Assert.AreEqual(1, harness.Writer.GetStatistics().AppendedEvents);
    }

    [TestMethod]
    public async Task Dispose_ClosesTheFile_SoItCanBeDeletedAndTheDirectoryTaken()
    {
        using JsonlHarness harness = JsonlHarness.Create();
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        string path = harness.Files().Single().Path;

        harness.Writer.Dispose();

        // On Windows an open file cannot be deleted. Elsewhere this proves little, so the ownership tests check the lock directly.
        File.Delete(path);
        Assert.IsFalse(File.Exists(path));
        using JsonlAuditWriter next = new(new JsonlAuditWriterOptions { DirectoryPath = harness.Path });
        Assert.IsNotNull(next);
    }

    [TestMethod]
    public async Task Dispose_NeverModifiesTheFiles()
    {
        using JsonlHarness harness = JsonlHarness.Create();
        for (int i = 0; i < 5; i++)
        {
            await harness.Writer.WriteAsync(TestEvents.Numbered(i), CancellationToken.None);
        }

        byte[] before = harness.Files().Single().Bytes;
        harness.Writer.Dispose();

        Assert.IsTrue(before.AsSpan().SequenceEqual(harness.Files().Single().Bytes));
    }
}
