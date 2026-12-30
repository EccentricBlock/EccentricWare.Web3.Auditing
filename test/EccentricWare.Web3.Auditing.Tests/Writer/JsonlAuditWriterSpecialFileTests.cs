using EccentricWare.Web3.Auditing.Tests.TestSupport;

namespace EccentricWare.Web3.Auditing.Tests.Writer;

/// <summary>What another program can put in the writer's directory: named pipes, links to them and file times .NET cannot hold.</summary>
[TestClass]
public sealed class JsonlAuditWriterSpecialFileTests
{
    private const string Oldest = "audit-20260101T000000000Z-000000.jsonl";
    private const string Newest = "audit-20260102T000000000Z-000000.jsonl";

    // ---- named pipes ----

    [TestMethod]
    [Timeout(60_000)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task APipeWhereTheLockFileBelongs_FailsTheConstructor_InsteadOfBlockingIt(bool throughALink)
    {
        RequirePipes();
        using TempDirectory elsewhere = new(); // declared first, so it outlives the link that leads into it
        using TempDirectory dir = new();
        string lockFile = dir.Combine(JsonlAuditWriter.LockFileName);
        string pipe = throughALink ? elsewhere.Combine("pipe") : lockFile;
        await MakePipeAsync(pipe);
        if (throughALink)
        {
            File.CreateSymbolicLink(lockFile, pipe);
        }

        Exception? error = Construct(Options(dir.Path), pipe);

        Assert.IsInstanceOfType<IOException>(error);
        Assert.Contains($"'{lockFile}'", error.Message);
        Assert.Contains("Remove it", error.Message);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ALinkToAPipeUnderTheNewestName_FailsTheConstructor_InsteadOfBlockingIt_AndReleasesTheLock()
    {
        RequirePipes();
        using TempDirectory elsewhere = new(); // declared first, so it outlives the link that leads into it
        using TempDirectory dir = new();
        string pipe = elsewhere.Combine("pipe");
        await MakePipeAsync(pipe);
        string link = dir.Combine(Newest);
        File.CreateSymbolicLink(link, pipe);

        Exception? error = Construct(Options(dir.Path), pipe);

        Assert.IsInstanceOfType<IOException>(error);
        Assert.Contains($"'{link}'", error.Message);
        Assert.Contains("Remove it", error.Message);
        File.Delete(link);
        using JsonlAuditWriter afterwards = new(Options(dir.Path));
        Assert.IsFalse(afterwards.GetStatistics().IsDegraded);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task APipeDirectlyUnderTheNewestName_IsNeverOpened_AndIsCountedAsAnEmptyFile()
    {
        RequirePipes();
        using TempDirectory dir = new();
        string pipe = dir.Combine(Newest);
        await MakePipeAsync(pipe);

        Exception? error = Construct(Options(dir.Path), pipe);

        Assert.IsNull(error);
        using JsonlAuditWriter writer = new(Options(dir.Path));
        Assert.AreEqual(0L, writer.GetStatistics().TotalBytesOnDisk);
        Assert.IsFalse(writer.GetStatistics().IsDegraded);
    }

    // Permissions are checked before the pipe can be looked at, so these are not recognised as pipes. Neither open waits.
    [TestMethod]
    [Timeout(60_000)]
    [DataRow(UnixFileMode.UserRead)]
    [DataRow(UnixFileMode.UserWrite)]
    [DataRow(UnixFileMode.None)]
    public async Task ALinkToAPipeThatMayNotBeReadAndWritten_UnderTheNewestName_IsReportedAsDegraded_AndNotRefused(UnixFileMode mode)
    {
        RequireDeniedAccess();
        using TempDirectory elsewhere = new();
        using TempDirectory dir = new();
        string pipe = elsewhere.Combine("pipe");
        await MakePipeAsync(pipe);
        UnixModes.Set(pipe, mode);
        File.CreateSymbolicLink(dir.Combine(Newest), pipe);

        Exception? error = Construct(Options(dir.Path), pipe);

        Assert.IsNull(error);
        using JsonlAuditWriter writer = new(Options(dir.Path));
        Assert.IsTrue(writer.GetStatistics().IsDegraded);
        Assert.AreEqual(0, writer.GetStatistics().IncompleteTailsFound);
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow(UnixFileMode.UserRead)]
    [DataRow(UnixFileMode.UserWrite)]
    [DataRow(UnixFileMode.None)]
    public async Task APipeThatMayNotBeReadAndWritten_WhereTheLockFileBelongs_FailsTheConstructorForItsPermissions(UnixFileMode mode)
    {
        RequireDeniedAccess();
        using TempDirectory dir = new();
        string pipe = dir.Combine(JsonlAuditWriter.LockFileName);
        await MakePipeAsync(pipe);
        UnixModes.Set(pipe, mode);

        Exception? error = Construct(Options(dir.Path), pipe);

        Assert.IsInstanceOfType<UnauthorizedAccessException>(error);
        Assert.Contains($"'{pipe}' (mode {Convert.ToString((int)mode, 8).PadLeft(4, '0')})", error.Message);
        Assert.Contains("named pipe", error.Message);
    }

    // Only a link is opened for writing too: a newest file that was made read-only is still inspected.
    [TestMethod]
    public void AReadOnlyNewestFile_IsStillRead()
    {
        RequireDeniedAccess();
        using TempDirectory dir = new();
        string path = dir.Combine(Newest);
        File.WriteAllText(path, "partial");
        UnixModes.Set(path, UnixFileMode.UserRead);

        using JsonlAuditWriter writer = new(Options(dir.Path));

        Assert.AreEqual(1, writer.GetStatistics().IncompleteTailsFound);
    }

    // A link to an ordinary file is not refused: the constructor follows it to see whether the file ends complete.
    [TestMethod]
    public void ALinkToAFileUnderTheNewestName_IsStillRead()
    {
        RequirePipes();
        using TempDirectory elsewhere = new(); // declared first, so it outlives the link that leads into it
        using TempDirectory dir = new();
        string target = elsewhere.Combine("target");
        File.WriteAllText(target, new string('x', 4096)); // no newline anywhere, so wherever it is read it is incomplete
        File.CreateSymbolicLink(dir.Combine(Newest), target);

        using JsonlAuditWriter writer = new(Options(dir.Path));

        Assert.AreEqual(1, writer.GetStatistics().IncompleteTailsFound);
        Assert.AreEqual(4096L, new FileInfo(target).Length, "the target is read and never changed");
    }

    [TestMethod]
    public void ALinkToAFileThatMayOnlyBeRead_IsReportedAsDegraded_WithoutBeingCountedAsATail()
    {
        RequireDeniedAccess();
        using TempDirectory elsewhere = new();
        using TempDirectory dir = new();
        string target = elsewhere.Combine("target");
        File.WriteAllText(target, "x\n");
        UnixModes.Set(target, UnixFileMode.UserRead);
        File.CreateSymbolicLink(dir.Combine(Newest), target);

        using JsonlAuditWriter writer = new(Options(dir.Path));

        // A link is opened for reading and writing, so that one that leads to a pipe cannot hold the constructor up.
        Assert.IsTrue(writer.GetStatistics().IsDegraded);
        Assert.AreEqual(0, writer.GetStatistics().IncompleteTailsFound);
    }

    // A rotation creates its file and a retention pass lists and deletes: neither opens what is already there, so a pipe cannot
    // hold either up.
    [TestMethod]
    [Timeout(60_000)]
    public async Task PipesUnderAuditNames_DoNotBlockARotationOrARetentionPass()
    {
        RequirePipes();
        using TempDirectory elsewhere = new();
        string target = elsewhere.Combine("pipe");
        await MakePipeAsync(target);
        ManualClock clock = new(new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero));
        using JsonlHarness harness = JsonlHarness.Create(
            path => new JsonlAuditWriterOptions { DirectoryPath = path, MaxEventBytes = 512, MaxFileBytes = 513, MaxTotalBytes = 513 },
            clock: clock);
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        // Older than the writer's files, so the quota takes them first, and at the two names the next rotation would use.
        string older = Path.Combine(harness.Path, Oldest);
        await MakePipeAsync(older);
        string next = Path.Combine(harness.Path, "audit-20260301T000000000Z-000001.jsonl");
        await MakePipeAsync(next);
        string linked = Path.Combine(harness.Path, "audit-20260301T000000000Z-000002.jsonl");
        File.CreateSymbolicLink(linked, target);

        Task<AuditReceipt> write = Task.Run(async () => await harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None));
        AuditReceipt receipt = await write.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status);
        Assert.IsFalse(File.Exists(older), "the quota pass removed the pipe without opening it");
        Assert.IsFalse(File.Exists(linked), "and the link to one");
        JsonlAuditWriterStatistics statistics = harness.Writer.GetStatistics();
        Assert.AreEqual(0L, statistics.DeletionFailures);
        Assert.IsTrue(File.Exists(target), "what a link leads to is never touched");
    }

    // ---- file times beyond the year 9999 ----

    [TestMethod]
    public async Task AFileTimeBeyondTheYear9999_DoesNotStopTheConstructor_AndTheFileIsCountedAndNotExpired()
    {
        using TempDirectory dir = TimeTestDirectory();
        string path = dir.Combine(Oldest);
        File.WriteAllText(path, "x\n");
        await SetTimeBeyondDotNetAsync(path);

        using JsonlAuditWriter writer = new(new JsonlAuditWriterOptions { DirectoryPath = dir.Path, MaxFileAge = TimeSpan.FromTicks(1) });
        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status);
        Assert.IsTrue(File.Exists(path), "a time that cannot be read does not say the file is old");
        JsonlAuditWriterStatistics statistics = writer.GetStatistics();
        Assert.AreEqual(2L + statistics.AppendedBytes, statistics.TotalBytesOnDisk);
        Assert.IsFalse(statistics.IsDegraded);
    }

    [TestMethod]
    public async Task AFileTimeBeyondTheYear9999_FoundByARetentionPass_DoesNotMakeAWriteThrow_AndTheQuotaStillTakesTheFile()
    {
        using TempDirectory dir = TimeTestDirectory();
        using JsonlAuditWriter writer = new(new JsonlAuditWriterOptions { DirectoryPath = dir.Path, MaxEventBytes = 512, MaxFileBytes = 513, MaxTotalBytes = 1100 });
        await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        string path = dir.Combine(Oldest);
        File.WriteAllText(path, "x\n");
        await SetTimeBeyondDotNetAsync(path);

        AuditReceipt second = await writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Accepted, second.Status);
        Assert.IsTrue(File.Exists(path), "there is room for it");

        AuditReceipt third = await writer.WriteAsync(TestEvents.Numbered(3), CancellationToken.None);
        AuditReceipt fourth = await writer.WriteAsync(TestEvents.Numbered(4), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Accepted, third.Status);
        Assert.AreEqual(AuditReceiptStatus.Accepted, fourth.Status);
        Assert.IsFalse(File.Exists(path), "the quota takes it, oldest first by name");
    }

    // ---- helpers ----

    private static JsonlAuditWriterOptions Options(string directory) => new() { DirectoryPath = directory };

    private static void RequirePipes()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows has no named pipes in the file system, and creating a symbolic link needs a privilege.");
        }
    }

    private static void RequireDeniedAccess()
    {
        if (!UnixModes.CanTestDeniedAccess)
        {
            Assert.Inconclusive("Needs Unix permissions and a process that does not bypass them.");
        }
    }

    private static async Task MakePipeAsync(string path)
    {
        TestProcess.Require("mkfifo");
        (int exit, _, string error) = await TestProcess.RunAsync("mkfifo", [path]);
        Assert.AreEqual(0, exit, error);
    }

    // The constructor on a thread of its own, so that one that blocks fails the test. Opening the pipe for reading and writing then
    // lets it go, so no thread is left behind.
    private static Exception? Construct(JsonlAuditWriterOptions options, string pipe)
    {
        Exception? error = null;
        Thread thread = new(() =>
        {
            try
            {
                using JsonlAuditWriter writer = new(options);
            }
            catch (Exception ex)
            {
                error = ex;
            }
        })
        {
            IsBackground = true,
        };
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(10)))
        {
            Release(pipe);
            thread.Join(TimeSpan.FromSeconds(10));
            Assert.Fail("The constructor was still blocked on the pipe after 10 seconds.");
        }

        return error;
    }

    private static void Release(string pipe)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(pipe, UnixModes.OwnerReadWrite); // a test may have taken away what this open needs
        }

        try
        {
            using FileStream stream = new(pipe, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        }
        catch (IOException)
        {
            // The open above let the constructor go, and the constructor then took the file lock before this stream could.
        }
    }

    // A temporary directory on a file system that keeps 64-bit times. /tmp often does not (ext4 stops in the year 2446), and Linux
    // has a tmpfs at /dev/shm.
    private static TempDirectory TimeTestDirectory() => new(Directory.Exists("/dev/shm") ? "/dev/shm" : null);

    private static async Task SetTimeBeyondDotNetAsync(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Needs touch and a file system that keeps such a time.");
        }

        TestProcess.Require("touch");
        (int exit, _, string error) = await TestProcess.RunAsync("touch", ["-d", "@300000000000", path]);
        Assert.AreEqual(0, exit, error);
        try
        {
            _ = File.GetLastWriteTimeUtc(path);
        }
        catch (ArgumentOutOfRangeException)
        {
            return;
        }

        Assert.Inconclusive("This file system cannot keep a time beyond the year 9999.");
    }
}
