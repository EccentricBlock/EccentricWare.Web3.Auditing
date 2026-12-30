using System.Security.Cryptography;

namespace EccentricWare.Web3.Auditing.Tests.Writer;

/// <summary>
/// Incomplete-tail detection (never modify existing bytes, start a new file, report degraded), exclusive ownership of the
/// directory, and the permissions the writer gives what it creates.
/// </summary>
[TestClass]
public sealed class JsonlAuditWriterTailAndOwnershipTests
{
    private static readonly int Line = TestEvents.Numbered(0).GetCanonicalEncodedSize() + 1;

    private static string Hash(string directory) =>
        Convert.ToHexString(SHA256.HashData([.. JsonlHarness.ReadFiles(directory).SelectMany(f => System.Text.Encoding.UTF8.GetBytes(f.Name).Concat(f.Bytes))]));

    private static JsonlAuditWriterOptions Options(string directory) => new() { DirectoryPath = directory };

    // ---- incomplete tail ----

    [TestMethod]
    public void AnIncompleteLastLine_IsDetectedAtStart_CountedAndReportedAsDegraded()
    {
        using TempDirectory dir = new();
        byte[] partial = [.. JsonlHarness.ExpectedLine(TestEvents.Numbered(1)), .. JsonlHarness.ExpectedLine(TestEvents.Numbered(2))[..40]];
        File.WriteAllBytes(dir.Combine("audit-20260101T000000000Z-000000.jsonl"), partial);

        using JsonlAuditWriter writer = new(Options(dir.Path));

        JsonlAuditWriterStatistics s = writer.GetStatistics();
        Assert.AreEqual(1, s.IncompleteTailsFound);
        Assert.IsTrue(s.IsDegraded);
        Assert.AreEqual(partial.Length, s.TotalBytesOnDisk);
        Assert.AreEqual(0, s.CurrentFileBytes, "no file is open until the first write");
    }

    [TestMethod]
    public void ANewestFileThatIsGoneWhenItsEndIsRead_IsLeftOut_AndDoesNotDegradeTheWriter()
    {
        // Another program removes the newest file after the listing read its length and before its last byte is read. No seam sits
        // there, so a link to nothing stands for it: it is listed with a length, and opening it finds no file.
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Creating a symbolic link needs a privilege on Windows.");
        }

        using TempDirectory dir = new();
        File.WriteAllBytes(dir.Combine("audit-20260101T000000000Z-000000.jsonl"), JsonlHarness.ExpectedLine(TestEvents.Numbered(0)));
        string link = dir.Combine("audit-20260102T000000000Z-000000.jsonl");
        File.CreateSymbolicLink(link, dir.Combine("removed"));
        CapturingLogger log = new();
        try
        {
            using JsonlAuditWriter writer = new(new JsonlAuditWriterOptions { DirectoryPath = dir.Path, Logger = log });

            JsonlAuditWriterStatistics s = writer.GetStatistics();
            Assert.IsFalse(s.IsDegraded, "a file that is not there is not damage");
            Assert.AreEqual(0, s.IncompleteTailsFound);
            Assert.AreEqual(Line, s.TotalBytesOnDisk, "the file that is gone is not counted");
            Assert.IsEmpty(log.Entries);
        }
        finally
        {
            File.Delete(link); // the directory's cleanup cannot set the mode of a link to nothing
        }
    }

    [TestMethod]
    public async Task AnIncompleteTail_IsNeverModified_TheWriterStartsANewFile_AndDegradedStaysSet()
    {
        using TempDirectory dir = new();
        string path = dir.Combine("audit-20260101T000000000Z-000000.jsonl");
        byte[] partial = [.. JsonlHarness.ExpectedLine(TestEvents.Numbered(1)), .. JsonlHarness.ExpectedLine(TestEvents.Numbered(2))[..40]];
        File.WriteAllBytes(path, partial);
        string before = Hash(dir.Path);

        using (JsonlAuditWriter writer = new(Options(dir.Path)))
        {
            Assert.AreEqual(before, Hash(dir.Path), "constructing the writer changes nothing");
            AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(3), CancellationToken.None);

            Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
            Assert.IsTrue(writer.GetStatistics().IsDegraded, "damage found at start does not clear by writing");
        }

        IReadOnlyList<AuditFileView> files = JsonlHarness.ReadFiles(dir.Path);
        Assert.HasCount(2, files, "a new file was started");
        Assert.IsTrue(partial.AsSpan().SequenceEqual(files[0].Bytes), "the damaged file is byte for byte what it was: not appended to, not truncated, not repaired");
        Assert.IsTrue(JsonlHarness.ExpectedLine(TestEvents.Numbered(3)).AsSpan().SequenceEqual(files[1].Bytes));
    }

    [TestMethod]
    public async Task AWriterAlwaysStartsANewFile_EvenWhenTheNewestFileIsComplete_AndExistingBytesAreNeverTouched()
    {
        using TempDirectory dir = new();
        string path = dir.Combine("audit-20260101T000000000Z-000000.jsonl");
        byte[] complete = [.. JsonlHarness.ExpectedLine(TestEvents.Numbered(1)), .. JsonlHarness.ExpectedLine(TestEvents.Numbered(2))];
        File.WriteAllBytes(path, complete);
        string before = Hash(dir.Path);

        using JsonlAuditWriter writer = new(Options(dir.Path));
        Assert.IsFalse(writer.GetStatistics().IsDegraded, "a file that ends in a newline is complete");
        Assert.AreEqual(0, writer.GetStatistics().IncompleteTailsFound);
        Assert.AreEqual(before, Hash(dir.Path));
        await writer.WriteAsync(TestEvents.Numbered(3), CancellationToken.None);

        IReadOnlyList<AuditFileView> files = JsonlHarness.ReadFiles(dir.Path);
        Assert.HasCount(2, files);
        Assert.IsTrue(complete.AsSpan().SequenceEqual(files[0].Bytes));
        Assert.IsFalse(writer.GetStatistics().IsDegraded);
    }

    [TestMethod]
    public void AnEmptyNewestFile_IsNotAnIncompleteTail()
    {
        using TempDirectory dir = new();
        File.WriteAllBytes(dir.Combine("audit-20260101T000000000Z-000000.jsonl"), []);

        using JsonlAuditWriter writer = new(Options(dir.Path));

        Assert.AreEqual(0, writer.GetStatistics().IncompleteTailsFound);
        Assert.IsFalse(writer.GetStatistics().IsDegraded);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "an empty file")]
    [DataRow(true, DisplayName = "a link to an empty file")]
    public void AnEmptyNewestFile_DoesNotHideTheTornTailOfTheFileBeforeIt(bool link)
    {
        if (link && OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Creating a symbolic link needs a privilege on Windows.");
        }

        using TempDirectory elsewhere = new(); // declared first, so it outlives the link that leads into it
        using TempDirectory dir = new();
        File.WriteAllBytes(dir.Combine("audit-20260101T000000000Z-000000.jsonl"), JsonlHarness.ExpectedLine(TestEvents.Numbered(1))[..30]);
        string newest = dir.Combine("audit-20260102T000000000Z-000001.jsonl");
        if (link)
        {
            File.WriteAllBytes(elsewhere.Combine("empty"), []);
            File.CreateSymbolicLink(newest, elsewhere.Combine("empty"));
        }
        else
        {
            File.WriteAllBytes(newest, []);
        }

        using JsonlAuditWriter writer = new(Options(dir.Path));

        Assert.AreEqual(1, writer.GetStatistics().IncompleteTailsFound);
        Assert.IsTrue(writer.GetStatistics().IsDegraded);
    }

    [TestMethod]
    [DataRow("removed", DisplayName = "to a file that is not there")]
    [DataRow("no-such-directory/removed", DisplayName = "into a directory that is not there")]
    public void ANewestLinkThatLeadsNowhere_DoesNotHideTheTornTailOfTheFileBeforeIt(string target)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Creating a symbolic link needs a privilege on Windows.");
        }

        using TempDirectory dir = new();
        File.WriteAllBytes(dir.Combine("audit-20260101T000000000Z-000000.jsonl"), JsonlHarness.ExpectedLine(TestEvents.Numbered(1))[..30]);
        string link = dir.Combine("audit-20260102T000000000Z-000001.jsonl");
        File.CreateSymbolicLink(link, dir.Combine(target));
        try
        {
            using JsonlAuditWriter writer = new(Options(dir.Path));

            Assert.AreEqual(1, writer.GetStatistics().IncompleteTailsFound);
            Assert.IsTrue(writer.GetStatistics().IsDegraded);
        }
        finally
        {
            File.Delete(link); // the directory's cleanup cannot set the mode of a link to nothing
        }
    }

    // A link is listed with the length of its own text, not of the file it leads to.
    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    public void ANewestLinkToACompleteFile_IsNotAnIncompleteTail_WhateverItsLength(int lines)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Creating a symbolic link needs a privilege on Windows.");
        }

        using TempDirectory elsewhere = new(); // declared first, so it outlives the link that leads into it
        using TempDirectory dir = new();
        string target = elsewhere.Combine("kept");
        File.WriteAllBytes(target, [.. Enumerable.Range(1, lines).SelectMany(n => JsonlHarness.ExpectedLine(TestEvents.Numbered(n)))]);
        File.CreateSymbolicLink(dir.Combine("audit-20260101T000000000Z-000000.jsonl"), target);

        using JsonlAuditWriter writer = new(Options(dir.Path));

        Assert.AreEqual(0, writer.GetStatistics().IncompleteTailsFound);
        Assert.IsFalse(writer.GetStatistics().IsDegraded);
    }

    [TestMethod]
    public void OnlyTheNewestFileIsInspected_AnOlderIncompleteFileDoesNotDegradeTheWriter()
    {
        using TempDirectory dir = new();
        File.WriteAllBytes(dir.Combine("audit-20260101T000000000Z-000000.jsonl"), [.. JsonlHarness.ExpectedLine(TestEvents.Numbered(1))[..30]]);
        File.WriteAllBytes(dir.Combine("audit-20260102T000000000Z-000000.jsonl"), JsonlHarness.ExpectedLine(TestEvents.Numbered(2)));

        using JsonlAuditWriter writer = new(Options(dir.Path));

        Assert.AreEqual(0, writer.GetStatistics().IncompleteTailsFound, "the newest file is complete; older damage is for the reader to skip");
        Assert.IsFalse(writer.GetStatistics().IsDegraded);
    }

    [TestMethod]
    public void TheNewestFileIsChosenByName_NotByWhichOneWasModifiedLast()
    {
        using TempDirectory dir = new();
        string older = dir.Combine("audit-20260101T000000000Z-000000.jsonl");
        string newer = dir.Combine("audit-20260102T000000000Z-000000.jsonl");
        File.WriteAllBytes(newer, JsonlHarness.ExpectedLine(TestEvents.Numbered(2))[..30]);
        File.WriteAllBytes(older, JsonlHarness.ExpectedLine(TestEvents.Numbered(1)));
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddMinutes(5)); // modified more recently, but named older

        using JsonlAuditWriter writer = new(Options(dir.Path));

        Assert.AreEqual(1, writer.GetStatistics().IncompleteTailsFound);
    }

    [TestMethod]
    public async Task AFileAbandonedAfterAFailedWrite_IsFoundAsAnIncompleteTailByTheNextWriter()
    {
        using FaultInjector faults = new();
        faults.FaultWrite(1, StreamFault.PartialWriteThenThrow);
        using JsonlHarness harness = JsonlHarness.Create(faults: faults);
        AuditReceipt receipt = await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        Assert.AreEqual(AuditReceiptStatus.Unknown, receipt.Status);
        byte[] partial = harness.Files().Single().Bytes;
        Assert.IsFalse(harness.Files().Single().EndsComplete);

        JsonlAuditWriter restarted = harness.Restart();

        Assert.AreEqual(1, restarted.GetStatistics().IncompleteTailsFound);
        Assert.IsTrue(restarted.GetStatistics().IsDegraded);
        Assert.IsTrue(partial.AsSpan().SequenceEqual(harness.Files().Single().Bytes), "still untouched");
    }

    [TestMethod]
    public void ANewestFileThatCannotBeRead_IsReportedAsDegraded_WithoutBeingCountedAsATail()
    {
        if (!UnixModes.CanTestDeniedAccess)
        {
            Assert.Inconclusive("Needs Unix permissions and a process that does not bypass them.");
        }

        using TempDirectory dir = new();
        string path = dir.Combine("audit-20260101T000000000Z-000000.jsonl");
        File.WriteAllBytes(path, JsonlHarness.ExpectedLine(TestEvents.Numbered(1)));
        UnixModes.Set(path, UnixFileMode.None);

        using JsonlAuditWriter writer = new(Options(dir.Path));

        Assert.IsTrue(writer.GetStatistics().IsDegraded, "a tail that cannot be read cannot be called complete");
        Assert.AreEqual(0, writer.GetStatistics().IncompleteTailsFound);
    }

    // ---- ownership ----

    [TestMethod]
    public void ASecondWriterOnTheSameDirectory_FailsWithAnIOException_WhileTheFirstIsAlive()
    {
        using TempDirectory dir = new();
        using JsonlAuditWriter first = new(Options(dir.Path));

        IOException error = Assert.ThrowsExactly<IOException>(() => new JsonlAuditWriter(Options(dir.Path)));

        Assert.IsNotNull(error.Message);
    }

    [TestMethod]
    public void TheSameDirectoryNamedDifferently_IsTheSameDirectory()
    {
        using TempDirectory dir = new();
        using JsonlAuditWriter first = new(Options(dir.Path));
        string roundabout = Path.Combine(dir.Path, "sub", "..") + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(Path.Combine(dir.Path, "sub"));

        Assert.ThrowsExactly<IOException>(() => new JsonlAuditWriter(Options(roundabout)));
    }

    [TestMethod]
    public async Task TheOwnershipLasts_UntilDispose_ThenANewWriterMayTakeTheDirectory()
    {
        using TempDirectory dir = new();
        JsonlAuditWriter first = new(Options(dir.Path));
        await first.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.ThrowsExactly<IOException>(() => new JsonlAuditWriter(Options(dir.Path)), "still held after a write");
        first.Dispose();
        using JsonlAuditWriter second = new(Options(dir.Path));

        AuditReceipt receipt = await second.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);
        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
    }

    [TestMethod]
    public void TwoWritersOnDifferentDirectories_DoNotInterfere()
    {
        using TempDirectory a = new();
        using TempDirectory b = new();

        using JsonlAuditWriter first = new(Options(a.Path));
        using JsonlAuditWriter second = new(Options(b.Path));

        Assert.AreNotEqual(first.WriterId, second.WriterId);
    }

    [TestMethod]
    public void ARejectedSecondWriter_DoesNotReleaseTheFirstWritersLock()
    {
        using TempDirectory dir = new();
        using JsonlAuditWriter first = new(Options(dir.Path));
        Assert.ThrowsExactly<IOException>(() => new JsonlAuditWriter(Options(dir.Path)));

        Assert.ThrowsExactly<IOException>(() => new JsonlAuditWriter(Options(dir.Path)), "the failed attempt must not have opened the way for the next one");
    }

    [TestMethod]
    public void AWriterThatFailsToStartAfterTakingTheLock_ReleasesIt()
    {
        if (!UnixModes.CanTestDeniedAccess)
        {
            Assert.Inconclusive("Needs Unix permissions and a process that does not bypass them.");
        }

        using TempDirectory dir = new();
        // Write and execute, no read: the lock file can be opened but the directory cannot be listed, so construction fails after the lock is taken.
        using (JsonlAuditWriter creator = new(Options(dir.Path)))
        {
        }

        UnixModes.Set(dir.Path, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            UnauthorizedAccessException error = Assert.ThrowsExactly<UnauthorizedAccessException>(() => new JsonlAuditWriter(Options(dir.Path)));
            Assert.Contains($"'{dir.Path}' (mode 0300) could not be listed", error.Message);
            Assert.Contains("chmod u+rx", error.Message);
            Assert.IsNotNull(error.InnerException);
        }
        finally
        {
            UnixModes.Set(dir.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        using JsonlAuditWriter afterwards = new(Options(dir.Path));
        Assert.IsNotNull(afterwards, "the lock taken by the failed construction was released");
    }

    // ---- what a refusal for lack of permission says ----

    private static void RequireDeniedAccess()
    {
        if (!UnixModes.CanTestDeniedAccess)
        {
            Assert.Inconclusive("Needs Unix permissions and a process that does not bypass them.");
        }
    }

    // The constructor with the mode of one path taken away, and the mode given back whatever happens.
    private static UnauthorizedAccessException Denied(string path, UnixFileMode mode, string directory)
    {
        UnixFileMode before = UnixModes.Get(path);
        UnixModes.Set(path, mode);
        try
        {
            return Assert.ThrowsExactly<UnauthorizedAccessException>(() => new JsonlAuditWriter(Options(directory)));
        }
        finally
        {
            UnixModes.Set(path, before);
        }
    }

    [TestMethod]
    [DataRow(UnixFileMode.UserRead, "0400")]
    [DataRow(UnixFileMode.None, "0000")]
    public void ALockFileThatMayNotBeReadAndWritten_IsNamedWithItsModeAndTheRemedy(UnixFileMode mode, string octal)
    {
        RequireDeniedAccess();
        using TempDirectory dir = new();
        new JsonlAuditWriter(Options(dir.Path)).Dispose();
        string lockFile = dir.Combine(JsonlAuditWriter.LockFileName);

        UnauthorizedAccessException error = Denied(lockFile, mode, dir.Path);

        Assert.Contains($"'{lockFile}' (mode {octal})", error.Message);
        Assert.Contains("reading and writing", error.Message);
        Assert.Contains("chmod u+rw", error.Message);
        Assert.IsNotNull(error.InnerException);
    }

    [TestMethod]
    [DataRow(UnixFileMode.UserRead | UnixFileMode.UserExecute, "0500", false, DisplayName = "not writable, no lock file")]
    [DataRow(UnixFileMode.UserRead | UnixFileMode.UserWrite, "0600", true, DisplayName = "not searchable")]
    public void ADirectoryThatMayNotBeUsed_IsNamedWithItsModeAndTheRemedy(UnixFileMode mode, string octal, bool withLockFile)
    {
        RequireDeniedAccess();
        using TempDirectory dir = new();
        if (withLockFile)
        {
            new JsonlAuditWriter(Options(dir.Path)).Dispose();
        }

        UnauthorizedAccessException error = Denied(dir.Path, mode, dir.Path);

        Assert.Contains($"'{dir.Combine(JsonlAuditWriter.LockFileName)}'", error.Message);
        Assert.Contains($"'{dir.Path}' (mode {octal})", error.Message);
        Assert.Contains("chmod u+rwx", error.Message);
    }

    [TestMethod]
    [DataRow(UnixFileMode.UserRead | UnixFileMode.UserExecute, false, DisplayName = "to be created in a directory that is not writable")]
    [DataRow(UnixFileMode.UserRead | UnixFileMode.UserWrite, true, DisplayName = "behind a directory that is not searchable")]
    public void ADirectoryThatCannotBeCreatedOrReached_IsNamedWithTheRemedy(UnixFileMode parentMode, bool exists)
    {
        RequireDeniedAccess();
        using TempDirectory dir = new();
        string path = dir.Combine("audit-out");
        if (exists)
        {
            new JsonlAuditWriter(Options(path)).Dispose();
        }

        UnauthorizedAccessException error = Denied(dir.Path, parentMode, path);

        Assert.Contains($"'{path}' could not be created or reached", error.Message);
        Assert.Contains("search (x) permission", error.Message);
        Assert.IsNotNull(error.InnerException);
    }

    // A squashfs mount is read-only for everyone, so this needs no privilege. Nothing can be written there by mistake.
    [TestMethod]
    [DataRow(false, DisplayName = "the lock file")]
    [DataRow(true, DisplayName = "a new subdirectory")]
    public void AReadOnlyFileSystem_IsNamedAsTheReason(bool subdirectory)
    {
        string? mount = null;
        if (OperatingSystem.IsLinux())
        {
            mount = File.ReadLines("/proc/self/mounts")
                .Select(line => line.Split(' '))
                .Where(fields => fields[2] == "squashfs" && fields[3].Split(',').Contains("ro"))
                .Select(fields => fields[1])
                .FirstOrDefault(path => Directory.Exists(path) && (UnixModes.Get(path) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0);
        }

        if (mount is null)
        {
            Assert.Inconclusive("Needs a read-only file system that is already mounted (Linux, squashfs).");
        }

        string directory = subdirectory ? Path.Combine(mount, "eccentricware-jsonl-test") : mount;

        IOException error = Assert.ThrowsExactly<IOException>(() => new JsonlAuditWriter(Options(directory)));

        Assert.Contains($"'{directory}'", error.Message);
        Assert.Contains("read-only file system", error.Message);
        Assert.IsNotNull(error.InnerException);
    }

    // ---- permissions (Unix) ----

    private static void RequireUnix()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Unix file modes do not exist on Windows: there the files inherit the directory's ACL, and this package does not change it.");
        }
    }

    [TestMethod]
    public async Task ADataFileIsCreatedWithMode0600_AndTheLockFileToo()
    {
        RequireUnix();
        using TempDirectory dir = new();
        using JsonlAuditWriter writer = new(Options(dir.Path));
        await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        string data = Directory.GetFiles(dir.Path, "audit-*.jsonl").Single();
        Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, UnixModes.Get(data));
        Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, UnixModes.Get(dir.Combine(JsonlAuditWriter.LockFileName)));
    }

    [TestMethod]
    public async Task EveryRotatedFile_IsCreatedWithMode0600()
    {
        RequireUnix();
        using JsonlHarness harness = JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, MaxEventBytes = Line - 1, MaxFileBytes = Line, MaxTotalBytes = 100L * Line });
        for (int i = 0; i < 4; i++)
        {
            await harness.Writer.WriteAsync(TestEvents.Numbered(i), CancellationToken.None);
        }

        Assert.HasCount(4, harness.Files());
        foreach (AuditFileView file in harness.Files())
        {
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, UnixModes.Get(file.Path), file.Name);
        }
    }

    [TestMethod]
    public void ADirectoryTheWriterCreates_GetsMode0700()
    {
        RequireUnix();
        using TempDirectory dir = new();
        string created = Path.Combine(dir.Path, "audit-out");

        using JsonlAuditWriter writer = new(Options(created));

        Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, UnixModes.Get(created));
    }

    [TestMethod]
    public void OnlyTheFinalDirectoryIsRestricted_MissingParentsGetTheSystemDefaultMode()
    {
        // Observed: Directory.CreateDirectory(path, mode) applies the mode to the last directory only. The writer does not create
        // the parents one by one, so they keep the system default. The documentation says so.
        RequireUnix();
        using TempDirectory dir = new();
        string parent = Path.Combine(dir.Path, "p1");
        string created = Path.Combine(parent, "audit-out");
        UnixFileMode before = UnixModes.Get(dir.Path);

        using JsonlAuditWriter writer = new(Options(created));

        Assert.AreEqual(UnixModes.OwnerAll, UnixModes.Get(created), "the directory that holds the files is 0700");
        Assert.IsTrue(Directory.Exists(parent));
        Assert.AreEqual(before, UnixModes.Get(dir.Path), "an existing ancestor is untouched");
    }

    [TestMethod]
    public async Task AReadOnlyDirectory_MakesTheNextFileUnopenable_SoTheWriteIsStorageUnavailable_NotUnknown()
    {
        if (!UnixModes.CanTestDeniedAccess)
        {
            Assert.Inconclusive("Needs Unix permissions and a process that does not bypass them.");
        }

        using JsonlHarness harness = JsonlHarness.Create();
        UnixModes.Set(harness.Path, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        AuditReceipt denied = await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        UnixModes.Set(harness.Path, UnixModes.OwnerAll);
        AuditReceipt recovered = await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Failed, denied.Status);
        Assert.AreEqual(AuditReceiptReason.StorageUnavailable, denied.Reason, "a real permission failure at open: nothing was written");
        Assert.AreEqual(AuditReceiptReason.Retained, recovered.Reason, "and the same event is written once the directory is writable again");
        Assert.IsFalse(harness.Writer.GetStatistics().IsDegraded);
    }

    [TestMethod]
    public void AnExistingDirectorysMode_IsLeftAlone()
    {
        RequireUnix();
        using TempDirectory dir = new();
        UnixFileMode open = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        UnixModes.Set(dir.Path, open);

        using JsonlAuditWriter writer = new(Options(dir.Path));
        writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None).ResultBlocking();

        Assert.AreEqual(open, UnixModes.Get(dir.Path), "the writer does not tighten a directory it did not create");
    }

    [TestMethod]
    [DataRow(UnixFileMode.GroupWrite, false, "0720", DisplayName = "writable by the group")]
    [DataRow(UnixFileMode.OtherWrite, false, "0702", DisplayName = "writable by others")]
    [DataRow(UnixFileMode.GroupWrite | UnixFileMode.OtherWrite, false, "0722", DisplayName = "writable by the group and others")]
    [DataRow(UnixFileMode.OtherWrite | UnixFileMode.StickyBit, false, "1702", DisplayName = "writable by others, sticky")]
    [DataRow(UnixFileMode.OtherWrite, true, "0702", DisplayName = "writable by others, the group allowed")]
    [DataRow(UnixFileMode.GroupWrite | UnixFileMode.OtherWrite, true, "0722", DisplayName = "writable by the group and others, the group allowed")]
    public void AnExistingDirectoryThatOthersMayWriteTo_IsRefused_WithAMessageThatSaysWhereAndWhatToDo(UnixFileMode extra, bool allowGroup, string octal)
    {
        RequireUnix();
        using TempDirectory dir = new();
        UnixModes.Set(dir.Path, UnixModes.OwnerAll | extra);

        IOException error = Assert.ThrowsExactly<IOException>(() => new JsonlAuditWriter(new JsonlAuditWriterOptions { DirectoryPath = dir.Path, AllowGroupWritableDirectory = allowGroup }));

        Assert.Contains($"'{dir.Path}'", error.Message);
        Assert.Contains($"mode {octal}", error.Message);
        Assert.Contains((extra & UnixFileMode.OtherWrite) == 0 ? "its group may write" : "every other user", error.Message);
        Assert.Contains("remove or replace", error.Message);
        // Where the group is allowed, the remedy leaves its permission alone.
        Assert.Contains(allowGroup ? "chmod o-w" : "chmod go-w", error.Message);
        Assert.Contains("subdirectory", error.Message);
        Assert.Contains("mount options", error.Message);
        // The setting is offered only where it would help.
        Assert.AreEqual((extra & UnixFileMode.OtherWrite) == 0, error.Message.Contains(nameof(JsonlAuditWriterOptions.AllowGroupWritableDirectory), StringComparison.Ordinal), error.Message);
        Assert.IsEmpty(Directory.GetFileSystemEntries(dir.Path), "not even the lock file");
    }

    [TestMethod]
    public async Task WithTheGroupAllowed_ADirectoryItsGroupMayWriteTo_IsUsed_AndItsModeIsLeftAlone()
    {
        RequireUnix();
        using TempDirectory dir = new();
        UnixFileMode shared = UnixModes.OwnerAll | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.SetGroup;
        UnixModes.Set(dir.Path, shared);

        using JsonlAuditWriter writer = new(new JsonlAuditWriterOptions { DirectoryPath = dir.Path, AllowGroupWritableDirectory = true });
        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
        Assert.AreEqual(shared, UnixModes.Get(dir.Path));
        Assert.AreEqual(UnixModes.OwnerReadWrite, UnixModes.Get(Directory.GetFiles(dir.Path, "audit-*.jsonl").Single()), "a file is still its owner's alone");
    }

    [TestMethod]
    public void ALinkToADirectory_IsJudgedByTheModeOfTheDirectory()
    {
        RequireUnix();
        using TempDirectory dir = new();
        string target = Path.Combine(dir.Path, "target");
        string link = Path.Combine(dir.Path, "link");
        Directory.CreateDirectory(target);
        UnixModes.Set(target, UnixModes.OwnerAll);
        Directory.CreateSymbolicLink(link, target);

        using (JsonlAuditWriter writer = new(Options(link)))
        {
        }

        UnixModes.Set(target, UnixModes.OwnerAll | UnixFileMode.GroupWrite);

        IOException error = Assert.ThrowsExactly<IOException>(() => new JsonlAuditWriter(Options(link)));

        Assert.Contains($"'{link}'", error.Message, "the path the host gave");
    }

    [TestMethod]
    public void ASubdirectoryOfADirectoryThatOthersMayWriteTo_IsCreatedAndUsed()
    {
        RequireUnix();
        using TempDirectory dir = new();
        UnixModes.Set(dir.Path, UnixModes.OwnerAll | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite);
        string created = Path.Combine(dir.Path, "audit-out");

        using JsonlAuditWriter writer = new(Options(created));

        Assert.AreEqual(UnixModes.OwnerAll, UnixModes.Get(created));
    }

    [TestMethod]
    public void AnExistingLockFilesMode_IsLeftAlone()
    {
        RequireUnix();
        using TempDirectory dir = new();
        string lockFile = dir.Combine(JsonlAuditWriter.LockFileName);
        File.WriteAllBytes(lockFile, []);
        UnixModes.Set(lockFile, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);

        using JsonlAuditWriter writer = new(Options(dir.Path));

        Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, UnixModes.Get(lockFile));
    }

    // ---- a file another program removes while the directory is listed ----

    [TestMethod]
    [Timeout(60_000)]
    public async Task AFileRemovedWhileTheDirectoryIsListed_DoesNotStopTheWriterFromStarting()
    {
        // Nothing can be hooked between the listing reading an entry and reading its length, so another thread races for it.
        // Correct code cannot fail here. Without the handling, many of these constructions throw FileNotFoundException.
        using TempDirectory dir = new();
        string[] files = [.. Enumerable.Range(0, 100).Select(i => dir.Combine($"audit-20260101T000000000Z-{i:D6}.jsonl"))];
        // Files that stay, with a later stamp, so the newest is one of them and its tail is complete. All of them must be counted
        // whatever is removed around them.
        foreach (int i in Enumerable.Range(0, 20))
        {
            File.WriteAllText(dir.Combine($"audit-20260102T000000000Z-{i:D6}.jsonl"), "x\n");
        }

        using ManualResetEventSlim created = new();
        using CancellationTokenSource stop = new();
        Task otherProgram = Task.Factory.StartNew(
            () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    // Empty files, so the constructor reads no tail: only the listing is raced.
                    foreach (string file in files)
                    {
                        File.WriteAllBytes(file, []);
                    }

                    created.Set();
                    foreach (string file in files)
                    {
                        File.Delete(file);
                    }
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        try
        {
            Assert.IsTrue(created.Wait(TimeSpan.FromSeconds(10)), "the other program's first files");
            for (int i = 0; i < 2000; i++)
            {
                using JsonlAuditWriter writer = new(Options(dir.Path));
                Assert.AreEqual(40L, writer.GetStatistics().TotalBytesOnDisk, "every file that stayed is counted");
                Assert.IsFalse(writer.GetStatistics().IsDegraded);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await otherProgram;
        }
    }
}
