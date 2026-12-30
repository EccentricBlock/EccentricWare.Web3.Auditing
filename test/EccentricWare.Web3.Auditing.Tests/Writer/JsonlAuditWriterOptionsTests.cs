namespace EccentricWare.Web3.Auditing.Tests.Writer;

/// <summary>The options: defaults, validation at construction (each rule on both sides of its boundary), identity and disposal.</summary>
[TestClass]
public sealed class JsonlAuditWriterOptionsTests
{
    private static JsonlAuditWriter Make(TempDirectory dir, Func<JsonlAuditWriterOptions, JsonlAuditWriterOptions>? change = null)
    {
        JsonlAuditWriterOptions options = new() { DirectoryPath = dir.Path };
        return new JsonlAuditWriter(change?.Invoke(options) ?? options);
    }

    [TestMethod]
    public void TheDefaults_AreTheDocumentedTrialValues()
    {
        JsonlAuditWriterOptions options = new() { DirectoryPath = "x" };

        Assert.AreEqual(4096, JsonlAuditWriterOptions.DefaultMaxEventBytes);
        Assert.AreEqual(16L * 1024 * 1024, JsonlAuditWriterOptions.DefaultMaxFileBytes);
        Assert.AreEqual(256L * 1024 * 1024, JsonlAuditWriterOptions.DefaultMaxTotalBytes);
        Assert.AreEqual(30, JsonlAuditWriterOptions.DefaultMaxFileAgeDays);
        Assert.AreEqual(32, JsonlAuditWriterOptions.DefaultMaxWaitingWrites);
        Assert.AreEqual(256, JsonlAuditWriterOptions.DefaultRecentKeyWindow);
        Assert.AreEqual(JsonlAuditWriterOptions.DefaultMaxEventBytes, options.MaxEventBytes);
        Assert.AreEqual(JsonlAuditWriterOptions.DefaultMaxFileBytes, options.MaxFileBytes);
        Assert.AreEqual(JsonlAuditWriterOptions.DefaultMaxTotalBytes, options.MaxTotalBytes);
        Assert.AreEqual(TimeSpan.FromDays(30), options.MaxFileAge);
        Assert.AreEqual(JsonlAuditWriterOptions.DefaultMaxWaitingWrites, options.MaxWaitingWrites);
        Assert.AreEqual(JsonlAuditWriterOptions.DefaultRecentKeyWindow, options.RecentKeyWindow);
        Assert.IsNull(options.WriterId);
        Assert.IsFalse(options.AllowGroupWritableDirectory, "a shared directory is opted into, never assumed");
        Assert.IsGreaterThanOrEqualTo(JsonlAuditWriterOptions.DefaultMaxFileBytes, JsonlAuditWriterOptions.DefaultMaxTotalBytes, "the quota holds at least one file");
        Assert.IsGreaterThan(JsonlAuditWriterOptions.DefaultMaxEventBytes, JsonlAuditWriterOptions.DefaultMaxFileBytes, "a file holds at least one default-sized line");
    }

    [TestMethod]
    public void ANullOptionsObject_Throws()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => new JsonlAuditWriter(null!));
    }

    [TestMethod]
    public void ANullOrBlankDirectoryPath_Throws_AndCreatesNothing()
    {
        using TempDirectory dir = new();

        Assert.ThrowsExactly<ArgumentNullException>(() => new JsonlAuditWriter(new JsonlAuditWriterOptions { DirectoryPath = null! }));
        Assert.ThrowsExactly<ArgumentException>(() => new JsonlAuditWriter(new JsonlAuditWriterOptions { DirectoryPath = string.Empty }));
        Assert.ThrowsExactly<ArgumentException>(() => new JsonlAuditWriter(new JsonlAuditWriterOptions { DirectoryPath = "   " }));
        Assert.IsEmpty(Directory.GetFileSystemEntries(dir.Path));
    }

    [TestMethod]
    public void MaxEventBytes_MustBeAtLeastTheSmallestValidEvent()
    {
        using TempDirectory dir = new();

        ArgumentOutOfRangeException error = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Make(dir, o => new JsonlAuditWriterOptions { DirectoryPath = o.DirectoryPath, MaxEventBytes = MemoryAuditWriterOptions.MinimumEventBytes - 1 }));
        Assert.AreEqual(nameof(JsonlAuditWriterOptions.MaxEventBytes), error.ParamName);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Make(dir, o => new JsonlAuditWriterOptions { DirectoryPath = o.DirectoryPath, MaxEventBytes = 0 }));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Make(dir, o => new JsonlAuditWriterOptions { DirectoryPath = o.DirectoryPath, MaxEventBytes = -5 }));
        using JsonlAuditWriter atTheBoundary = Make(dir, o => new JsonlAuditWriterOptions { DirectoryPath = o.DirectoryPath, MaxEventBytes = MemoryAuditWriterOptions.MinimumEventBytes, MaxFileBytes = 1000, MaxTotalBytes = 1000 });
        Assert.IsNotNull(atTheBoundary);
    }

    [TestMethod]
    public void MaxFileBytes_MustHoldOneMaximalLineAndItsNewline()
    {
        using TempDirectory dir = new();
        JsonlAuditWriterOptions Options(long maxFileBytes) => new() { DirectoryPath = dir.Path, MaxEventBytes = 200, MaxFileBytes = maxFileBytes, MaxTotalBytes = 10_000 };

        ArgumentOutOfRangeException error = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new JsonlAuditWriter(Options(200)));
        Assert.AreEqual(nameof(JsonlAuditWriterOptions.MaxFileBytes), error.ParamName);
        using JsonlAuditWriter atTheBoundary = new(Options(201));
        Assert.IsNotNull(atTheBoundary);
    }

    [TestMethod]
    public void MaxTotalBytes_MustHoldAtLeastOneFile()
    {
        using TempDirectory dir = new();
        JsonlAuditWriterOptions Options(long maxTotalBytes) => new() { DirectoryPath = dir.Path, MaxEventBytes = 200, MaxFileBytes = 1000, MaxTotalBytes = maxTotalBytes };

        ArgumentOutOfRangeException error = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new JsonlAuditWriter(Options(999)));
        Assert.AreEqual(nameof(JsonlAuditWriterOptions.MaxTotalBytes), error.ParamName);
        using JsonlAuditWriter atTheBoundary = new(Options(1000));
        Assert.IsNotNull(atTheBoundary);
    }

    [TestMethod]
    public void MaxFileAge_MustBePositive()
    {
        using TempDirectory dir = new();

        ArgumentOutOfRangeException error = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new JsonlAuditWriter(new JsonlAuditWriterOptions { DirectoryPath = dir.Path, MaxFileAge = TimeSpan.Zero }));
        Assert.AreEqual(nameof(JsonlAuditWriterOptions.MaxFileAge), error.ParamName);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new JsonlAuditWriter(new JsonlAuditWriterOptions { DirectoryPath = dir.Path, MaxFileAge = TimeSpan.FromTicks(-1) }));
        using JsonlAuditWriter atTheBoundary = new(new JsonlAuditWriterOptions { DirectoryPath = dir.Path, MaxFileAge = TimeSpan.FromTicks(1) });
        using TempDirectory other = new();
        using JsonlAuditWriter forever = new(new JsonlAuditWriterOptions { DirectoryPath = other.Path, MaxFileAge = TimeSpan.MaxValue });
        Assert.IsNotNull(forever);
    }

    [TestMethod]
    public void MaxWaitingWrites_MayBeZero_ButNotNegative()
    {
        using TempDirectory dir = new();

        ArgumentOutOfRangeException error = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new JsonlAuditWriter(new JsonlAuditWriterOptions { DirectoryPath = dir.Path, MaxWaitingWrites = -1 }));
        Assert.AreEqual(nameof(JsonlAuditWriterOptions.MaxWaitingWrites), error.ParamName);
        using JsonlAuditWriter none = new(new JsonlAuditWriterOptions { DirectoryPath = dir.Path, MaxWaitingWrites = 0 });
        Assert.IsNotNull(none);
    }

    [TestMethod]
    public async Task MaxWaitingWrites_OfIntMaxValue_Works_ItDoesNotOverflowIntoRefusingEveryWrite()
    {
        using TempDirectory dir = new();
        using JsonlAuditWriter writer = new(new JsonlAuditWriterOptions { DirectoryPath = dir.Path, MaxWaitingWrites = int.MaxValue });

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status);
        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
    }

    [TestMethod]
    public async Task MaxEventBytes_OfIntMaxValue_IsAccepted_WithoutAHugeAllocationOrAnOverflow()
    {
        using TempDirectory dir = new();
        long before = GC.GetAllocatedBytesForCurrentThread();

        using JsonlAuditWriter writer = new(new JsonlAuditWriterOptions { DirectoryPath = dir.Path, MaxEventBytes = int.MaxValue, MaxFileBytes = long.MaxValue, MaxTotalBytes = long.MaxValue });

        Assert.IsLessThan(1024 * 1024, GC.GetAllocatedBytesForCurrentThread() - before, "the line buffer is sized for the largest possible record, not for the option");
        AuditReceipt receipt = await writer.WriteAsync(OutcomeBattery.OversizedEvent(), CancellationToken.None);
        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason, "a large event fits the capped buffer");
    }

    [TestMethod]
    public void TheLineBufferCeiling_IsAboveTheLargestValidRecord_SoCappingTheBufferNeverCutsAnEventOff()
    {
        TestEnv.RequireNonAsciiIdentifiers();

        Assert.IsGreaterThanOrEqualTo(MaximalEvents.DecisionSize(), JsonlAuditWriter.LargestRecordBytes, "raise LargestRecordBytes if the model grew");
        Assert.IsGreaterThanOrEqualTo(MaximalEvents.VerificationSpec().Build().GetCanonicalEncodedSize(), JsonlAuditWriter.LargestRecordBytes);
        Assert.IsGreaterThanOrEqualTo(MaximalEvents.OutcomeSpec().Build().GetCanonicalEncodedSize(), JsonlAuditWriter.LargestRecordBytes);
    }

    [TestMethod]
    public void MaxEventBytes_MustBeLessThanMaxFileBytes_AtAnyMagnitude_WithoutOverflow()
    {
        using TempDirectory dir = new();
        JsonlAuditWriterOptions Options(int maxEventBytes, long maxFileBytes) => new() { DirectoryPath = dir.Path, MaxEventBytes = maxEventBytes, MaxFileBytes = maxFileBytes, MaxTotalBytes = long.MaxValue };

        ArgumentOutOfRangeException equal = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new JsonlAuditWriter(Options(int.MaxValue, int.MaxValue)));
        Assert.AreEqual(nameof(JsonlAuditWriterOptions.MaxFileBytes), equal.ParamName);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new JsonlAuditWriter(Options(int.MaxValue, int.MaxValue - 1L)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new JsonlAuditWriter(Options(4096, 4096)));
        using JsonlAuditWriter justEnough = new(Options(int.MaxValue, int.MaxValue + 1L));
        Assert.IsNotNull(justEnough);
    }

    [TestMethod]
    public void RecentKeyWindow_MustBePositive()
    {
        using TempDirectory dir = new();

        ArgumentOutOfRangeException error = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new JsonlAuditWriter(new JsonlAuditWriterOptions { DirectoryPath = dir.Path, RecentKeyWindow = 0 }));
        Assert.AreEqual(nameof(JsonlAuditWriterOptions.RecentKeyWindow), error.ParamName);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new JsonlAuditWriter(new JsonlAuditWriterOptions { DirectoryPath = dir.Path, RecentKeyWindow = -3 }));
        using JsonlAuditWriter atTheBoundary = new(new JsonlAuditWriterOptions { DirectoryPath = dir.Path, RecentKeyWindow = 1 });
        Assert.IsNotNull(atTheBoundary);
    }

    [TestMethod]
    public void AnInvalidOption_ThrowsBeforeTheDirectoryOrTheLockFileIsCreated()
    {
        using TempDirectory dir = new();
        string target = dir.Combine("not-created");

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new JsonlAuditWriter(new JsonlAuditWriterOptions { DirectoryPath = target, RecentKeyWindow = 0 }));
        Assert.ThrowsExactly<ArgumentException>(() => new JsonlAuditWriter(new JsonlAuditWriterOptions { DirectoryPath = target, WriterId = "bad id" }));

        Assert.IsFalse(Directory.Exists(target));
    }

    [TestMethod]
    public void WriterId_IsGeneratedPerInstance_OrTakenFromTheOptions_AndValidatedLikeAnIdentifier()
    {
        using TempDirectory a = new();
        using TempDirectory b = new();
        using JsonlAuditWriter first = Make(a);
        using JsonlAuditWriter second = Make(b);
        using TempDirectory c = new();
        using JsonlAuditWriter named = Make(c, o => new JsonlAuditWriterOptions { DirectoryPath = o.DirectoryPath, WriterId = "jsonl:host-1" });

        Assert.StartsWith("jsonl:", first.WriterId);
        Assert.AreNotEqual(first.WriterId, second.WriterId, "two writers must never share an identity");
        Assert.AreEqual("jsonl:host-1", named.WriterId);
        Assert.AreEqual("jsonl:host-1", ViaInterface.Of(named).WriterId, "the interface member reports the same identity");
        Assert.AreEqual(AuditWriterDurability.BestEffortPersistent, ViaInterface.Of(first).Durability);
        foreach (string bad in new[] { string.Empty, "has space", "quo\"te", new string('x', 65) })
        {
            using TempDirectory d = new();
            Assert.ThrowsExactly<ArgumentException>(() => new JsonlAuditWriter(new JsonlAuditWriterOptions { DirectoryPath = d.Path, WriterId = bad }), bad);
        }
    }

    [TestMethod]
    public void ARelativeDirectoryPath_IsResolvedOnceAtConstruction()
    {
        using TempDirectory dir = new();
        string original = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(dir.Path);
            using JsonlAuditWriter writer = new(new JsonlAuditWriterOptions { DirectoryPath = "relative-audit" });
            Directory.SetCurrentDirectory(original);

            writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None).ResultBlocking();

            Assert.IsTrue(Directory.Exists(dir.Combine("relative-audit")));
            Assert.IsNotEmpty(Directory.GetFiles(dir.Combine("relative-audit"), "audit-*.jsonl"), "the file was written under the directory resolved at construction, not the current one");
        }
        finally
        {
            Directory.SetCurrentDirectory(original);
        }
    }

    [TestMethod]
    public void ANestedDirectoryThatDoesNotExist_IsCreated_AndAnExistingOneIsReused()
    {
        using TempDirectory dir = new();
        string nested = Path.Combine(dir.Path, "a", "b", "c");

        using (JsonlAuditWriter writer = new(new JsonlAuditWriterOptions { DirectoryPath = nested }))
        {
            Assert.IsTrue(Directory.Exists(nested));
            Assert.AreEqual(AuditWriterDurability.BestEffortPersistent, writer.Durability);
        }

        using JsonlAuditWriter again = new(new JsonlAuditWriterOptions { DirectoryPath = nested });
        Assert.IsNotNull(again);
    }

    [TestMethod]
    public void ADirectoryPathThatIsAFile_Throws_AndLeavesTheFileAlone()
    {
        using TempDirectory dir = new();
        string file = dir.Combine("not-a-directory");
        File.WriteAllText(file, "keep");

        Assert.ThrowsExactly<IOException>(() => new JsonlAuditWriter(new JsonlAuditWriterOptions { DirectoryPath = file }));

        Assert.AreEqual("keep", File.ReadAllText(file));
    }
}
