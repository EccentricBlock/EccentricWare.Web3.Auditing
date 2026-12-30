using System.Text;

namespace EccentricWare.Web3.Auditing.Tests.Writer;

/// <summary>
/// The order of the writer's files (a restart must never reuse a freed suffix, and a long suffix sorts by value), the arithmetic of
/// the quota at the top of the 64-bit range, and a deletion that fails with an access error.
/// </summary>
[TestClass]
public sealed class JsonlAuditWriterFileOrderAndOverflowTests
{
    private static readonly int Record = TestEvents.Numbered(0).GetCanonicalEncodedSize();
    private static readonly int Line = Record + 1;

    // The stamp every file gets while this clock does not move: 20260101T000000000Z.
    private static readonly DateTimeOffset FixedInstant = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const string FixedStamp = "20260101T000000000Z";

    private static Func<string, JsonlAuditWriterOptions> OneLinePerFile(long maxTotalBytes, TimeSpan? maxAge = null) =>
        dir => new JsonlAuditWriterOptions
        {
            DirectoryPath = dir,
            MaxEventBytes = Record,
            MaxFileBytes = Line,
            MaxTotalBytes = maxTotalBytes,
            MaxFileAge = maxAge ?? TimeSpan.FromDays(30),
            RecentKeyWindow = 1000,
        };

    private static string LineText(int n) => Encoding.UTF8.GetString(JsonlHarness.ExpectedLine(TestEvents.Numbered(n))).TrimEnd('\n');

    private static async Task WriteAsync(JsonlAuditWriter writer, int n)
    {
        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(n), CancellationToken.None);
        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason, $"event {n}");
    }

    // ---- quota arithmetic ----

    [TestMethod]
    public async Task AQuotaCheckNearLongMaxValue_DoesNotOverflow()
    {
        JsonlAuditWriterOptions Options(string dir) => new() { DirectoryPath = dir, MaxEventBytes = Record, MaxFileBytes = long.MaxValue - 10, MaxTotalBytes = long.MaxValue };
        using JsonlHarness harness = JsonlHarness.Create(Options);
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        JsonlAuditWriter second = harness.Restart(Options);

        await second.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);

        // The closed file plus MaxFileBytes (the room for the new file) cannot fit in MaxTotalBytes, so the closed file goes.
        Assert.AreEqual(1, second.GetStatistics().QuotaDeletedFiles);
        Assert.AreEqual(Line, second.GetStatistics().QuotaDeletedBytes);
        Assert.HasCount(1, harness.Files());
    }

    [TestMethod]
    public async Task AQuotaOfLongMaxValueWithAFileOfLongMaxValue_KeepsOnlyTheCurrentFile()
    {
        JsonlAuditWriterOptions Options(string dir) => new() { DirectoryPath = dir, MaxEventBytes = Record, MaxFileBytes = long.MaxValue, MaxTotalBytes = long.MaxValue };
        using JsonlHarness harness = JsonlHarness.Create(Options);
        await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        JsonlAuditWriter second = harness.Restart(Options);

        await second.WriteAsync(TestEvents.Numbered(2), CancellationToken.None);

        Assert.AreEqual(1, second.GetStatistics().QuotaDeletedFiles, "no closed file fits beside a current file that may grow to the whole quota");
        Assert.AreEqual(Line, second.GetStatistics().TotalBytesOnDisk, "only the current file is left");
        Assert.HasCount(1, harness.Files());
    }

    // ---- file order ----

    [TestMethod]
    public async Task ARestartAtTheSameTimestamp_DoesNotReuseASuffixRetentionFreed_SoNameOrderStaysCreationOrder()
    {
        // The clock never moves, so every file has the same stamp and only the suffix tells them apart. Three files fit.
        using JsonlHarness harness = JsonlHarness.Create(OneLinePerFile(3L * Line), clock: new ManualClock(FixedInstant));
        for (int i = 1; i <= 4; i++)
        {
            await WriteAsync(harness.Writer, i); // files 0..3: writing event 4 deletes the file of event 1 (suffix 0)
        }

        Assert.DoesNotContain(LineText(1), harness.AllLines(), "precondition: suffix 0 is free");
        JsonlAuditWriter second = harness.Restart(OneLinePerFile(3L * Line));

        await WriteAsync(second, 5);
        await WriteAsync(second, 6);

        // Oldest first: events 2, 3 and then 4 and 5 have gone. A reused suffix 0 or 1 would have put event 5 or 6 first in name
        // order, and retention would have deleted it before the older events 3 and 4.
        string Ids() => string.Join(", ", harness.Files().Select(f => $"{f.Name[^12..^6]}:{string.Join("+", f.CompleteLines().Select(l => Encoding.UTF8.GetString(l).Split("evt-")[1][..8]))}"));
        CollectionAssert.AreEqual(new[] { LineText(4), LineText(5), LineText(6) }, harness.AllLines().ToArray(), $"files in name order (suffix:event): {Ids()}");
        string[] names = [.. harness.Files().Select(f => f.Name)];
        Assert.IsTrue(names.All(n => n.StartsWith("audit-" + FixedStamp + "-", StringComparison.Ordinal)));
        Assert.IsTrue(names.Zip(names.Skip(1), (a, b) => string.CompareOrdinal(a, b) < 0).All(x => x), "the suffixes increase");
        Assert.IsGreaterThanOrEqualTo(3, int.Parse(names[0].Split('-')[2].Split('.')[0], System.Globalization.CultureInfo.InvariantCulture), "above every suffix the first writer used and kept");
    }

    [TestMethod]
    public async Task ASuffixOfSevenDigits_SortsAfterOneOfSixDigits_SoRetentionDeletesByValueNotByText()
    {
        using TempDirectory dir = new();
        string older = dir.Combine($"audit-{FixedStamp}-999999.jsonl");
        string newer = dir.Combine($"audit-{FixedStamp}-1000000.jsonl");
        File.WriteAllBytes(older, JsonlHarness.ExpectedLine(TestEvents.Numbered(10)));
        File.WriteAllBytes(newer, JsonlHarness.ExpectedLine(TestEvents.Numbered(11)));
        ManualClock clock = new(DateTimeOffset.UtcNow);

        // Room for one closed file beside the current one: the older of the two existing files must go.
        using JsonlAuditWriter writer = JsonlHarness.NewWriter(OneLinePerFile(2L * Line)(dir.Path), clock, null);
        await WriteAsync(writer, 12);

        Assert.IsFalse(File.Exists(older), "999999 is the older file: 1000000 is greater as a number");
        Assert.IsTrue(File.Exists(newer));
        Assert.AreEqual(1, writer.GetStatistics().QuotaDeletedFiles);
        Assert.AreEqual(Line, writer.GetStatistics().TotalBytesOnDisk - writer.GetStatistics().CurrentFileBytes, "the writer counted both long-suffix files");
    }

    [TestMethod]
    public async Task ASuffixLongerThanAnyNumberFits_IsStorageUnavailableUntilThatFileIsRemoved_NeverAWrongName()
    {
        using TempDirectory dir = new();
        string huge = dir.Combine("audit-20250101T000000000Z-99999999999999999999999999.jsonl");
        File.WriteAllBytes(huge, JsonlHarness.ExpectedLine(TestEvents.Numbered(10)));
        ManualClock clock = new(FixedInstant);
        using JsonlAuditWriter writer = JsonlHarness.NewWriter(OneLinePerFile(100L * Line)(dir.Path), clock, null);

        AuditReceipt blocked = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        AuditReceipt stillBlocked = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable), (blocked.Status, blocked.Reason), "nothing was written, because no greater number can be named");
        Assert.AreEqual(AuditReceiptReason.StorageUnavailable, stillBlocked.Reason, "a later timestamp does not make a smaller number newer");

        File.Delete(huge);

        await WriteAsync(writer, 1); // the same writer: it looks again
        Assert.AreEqual(0, Sequence(Path.GetFileName(Directory.GetFiles(dir.Path, "audit-*.jsonl").Single())));
    }

    // ---- the number in the name orders the files, whatever the clock does ----

    private static int Sequence(string name) => int.Parse(name.Split('-')[2].Split('.')[0], System.Globalization.CultureInfo.InvariantCulture);

    [TestMethod]
    public async Task AClockSteppedBackwards_TheQuotaStillDeletesTheOldestWrittenFileFirst()
    {
        using JsonlHarness harness = JsonlHarness.Create(OneLinePerFile(3L * Line), clock: new ManualClock(FixedInstant));
        await WriteAsync(harness.Writer, 1);
        await WriteAsync(harness.Writer, 2);
        harness.Clock.Advance(TimeSpan.FromHours(-1));
        await WriteAsync(harness.Writer, 3);

        await WriteAsync(harness.Writer, 4); // room for two closed files: the file of event 1 goes

        CollectionAssert.AreEquivalent(new[] { LineText(2), LineText(3), LineText(4) }, harness.AllLines().ToArray());
        CollectionAssert.AreEquivalent(new[] { 1, 2, 3 }, harness.Files().Select(f => Sequence(f.Name)).ToArray(), "one number after another, whatever the timestamp says");
    }

    [TestMethod]
    public async Task ARestartWithTheClockBehind_ContinuesFromTheGreatestNumber_AndDeletesTheExistingFileFirst()
    {
        using TempDirectory dir = new();
        string first = dir.Combine("audit-20260301T000000000Z-000005.jsonl");
        string second = dir.Combine("audit-20260201T000000000Z-000007.jsonl");
        File.WriteAllBytes(first, JsonlHarness.ExpectedLine(TestEvents.Numbered(10)));
        File.WriteAllBytes(second, JsonlHarness.ExpectedLine(TestEvents.Numbered(11)));
        using JsonlAuditWriter writer = JsonlHarness.NewWriter(OneLinePerFile(2L * Line)(dir.Path), new ManualClock(FixedInstant), null);

        await WriteAsync(writer, 12);

        Assert.IsFalse(File.Exists(first), "000005 was written before 000007, whatever their timestamps say");
        Assert.IsTrue(File.Exists(second));
        Assert.IsTrue(File.Exists(dir.Combine($"audit-{FixedStamp}-000008.jsonl")), string.Join(", ", Directory.GetFiles(dir.Path)));
    }

    [TestMethod]
    public void TheNewestFileWhoseEndIsChecked_IsTheOneWithTheGreatestNumber()
    {
        using TempDirectory dir = new();
        File.WriteAllBytes(dir.Combine("audit-20260102T000000000Z-000000.jsonl"), JsonlHarness.ExpectedLine(TestEvents.Numbered(1)));
        File.WriteAllBytes(dir.Combine("audit-20260101T000000000Z-000001.jsonl"), JsonlHarness.ExpectedLine(TestEvents.Numbered(2))[..30]);

        using JsonlAuditWriter writer = new(new JsonlAuditWriterOptions { DirectoryPath = dir.Path });

        Assert.AreEqual(1, writer.GetStatistics().IncompleteTailsFound, "written after the file with the later timestamp: the clock had stepped back");
    }

    [TestMethod]
    public async Task FilesOfOneNumber_AreOrderedByTheirTimestamps()
    {
        // Files of an earlier version started at zero for every timestamp.
        using TempDirectory dir = new();
        string older = dir.Combine("audit-20250101T000000000Z-000000.jsonl");
        string newer = dir.Combine("audit-20250102T000000000Z-000000.jsonl");
        File.WriteAllBytes(newer, JsonlHarness.ExpectedLine(TestEvents.Numbered(11)));
        File.WriteAllBytes(older, JsonlHarness.ExpectedLine(TestEvents.Numbered(10)));
        using JsonlAuditWriter writer = JsonlHarness.NewWriter(OneLinePerFile(2L * Line)(dir.Path), new ManualClock(FixedInstant), null);

        await WriteAsync(writer, 12);

        Assert.IsFalse(File.Exists(older));
        Assert.IsTrue(File.Exists(newer));
    }

    // ---- file names with digits that are not ASCII ----

    // Arabic-Indic zeros: char.IsDigit and a Unicode-aware \d accept them, so a name pattern written with \d would claim this file.
    private const string ArabicIndicZeros = "\u0660\u0660\u0660\u0660\u0660\u0660";

    [TestMethod]
    [DataRow("20200101T000000000Z", "\u0660\u0660\u0660\u0660\u0660\u0660", DisplayName = "Arabic-Indic digits in the suffix")]
    [DataRow("\u0662\u0660\u0662\u0660\u0660\u0661\u0660\u0661T\u0660\u0660\u0660\u0660\u0660\u0660\u0660\u0660\u0660Z", "000000", DisplayName = "Arabic-Indic digits in the timestamp")]
    public async Task AFileWhoseNameHasDigitsThatAreNotAscii_IsNotTheWritersAndIsNeverDeletedOrCounted(string stamp, string suffix)
    {
        using TempDirectory dir = new();
        string foreign = dir.Combine($"audit-{stamp}-{suffix}.jsonl");
        byte[] content = JsonlHarness.ExpectedLine(TestEvents.Numbered(900));
        File.WriteAllBytes(foreign, content);
        ManualClock clock = new(DateTimeOffset.UtcNow);

        // A quota of one line leaves no room for any closed file: every file the writer owns is deleted as soon as it is closed.
        using JsonlAuditWriter writer = JsonlHarness.NewWriter(OneLinePerFile(Line)(dir.Path), clock, null);
        Assert.AreEqual(0, writer.GetStatistics().TotalBytesOnDisk, "the foreign file is not counted when the writer starts");
        await WriteAsync(writer, 1);
        await WriteAsync(writer, 2);
        await WriteAsync(writer, 3);

        Assert.IsTrue(File.Exists(foreign), "a file that does not match the writer's name pattern is never deleted");
        CollectionAssert.AreEqual(content, File.ReadAllBytes(foreign));
        JsonlAuditWriterStatistics s = writer.GetStatistics();
        Assert.AreEqual(2, s.QuotaDeletedFiles, "only the writer's own closed files were deleted");
        Assert.AreEqual(2L * Line, s.QuotaDeletedBytes);
        Assert.AreEqual(Line, s.TotalBytesOnDisk, "the current file only: the foreign file is not counted");
    }

    [TestMethod]
    public async Task AFileWithANonAsciiSuffixAtTheCurrentStamp_DoesNotChangeTheNumberingOfTheWritersFiles()
    {
        // At the clock's own stamp the foreign file would be the newest file. If it were recognised, its suffix could not be parsed
        // and the writer would treat the stamp as used up: every write would fail until the clock moved.
        using TempDirectory dir = new();
        File.WriteAllBytes(dir.Combine($"audit-{FixedStamp}-{ArabicIndicZeros}.jsonl"), JsonlHarness.ExpectedLine(TestEvents.Numbered(900)));
        ManualClock clock = new(FixedInstant);
        using JsonlAuditWriter writer = JsonlHarness.NewWriter(OneLinePerFile(100L * Line)(dir.Path), clock, null);

        await WriteAsync(writer, 1);

        Assert.IsTrue(File.Exists(dir.Combine($"audit-{FixedStamp}-000000.jsonl")), "the writer's first file is number 0: the foreign file took no part in the numbering");
    }

    // ---- a deletion that fails with an access error ----

    [TestMethod]
    public async Task AnUnauthorizedAccessExceptionFromAQuotaDeletion_IsCountedAndDegraded_AndNeverFailsTheAppend()
    {
        using TempDirectory dir = new();
        ManualClock clock = new(DateTimeOffset.UtcNow);
        using (JsonlAuditWriter first = JsonlHarness.NewWriter(OneLinePerFile(100L * Line)(dir.Path), clock, null))
        {
            for (int i = 1; i <= 4; i++)
            {
                await WriteAsync(first, i);
            }
        }

        List<string> attempts = [];
        using JsonlAuditWriter second = new(OneLinePerFile(2L * Line)(dir.Path), clock, null, path =>
        {
            attempts.Add(path);
            throw new UnauthorizedAccessException("injected: access to the file was denied");
        });

        AuditReceipt receipt = await second.WriteAsync(TestEvents.Numbered(50), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status, "a file that cannot be deleted must not fail the append");
        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
        JsonlAuditWriterStatistics s = second.GetStatistics();
        Assert.AreEqual(1, s.DeletionFailures, "the quota pass stops at the first failure");
        Assert.AreEqual(0, s.QuotaDeletedFiles);
        Assert.AreEqual(0, s.QuotaDeletedBytes);
        Assert.IsTrue(s.IsDegraded);
        Assert.HasCount(1, attempts);
        Assert.HasCount(5, Directory.GetFiles(dir.Path, "audit-*.jsonl"), "nothing was deleted and the new file was written");
    }

    [TestMethod]
    public async Task AnUnauthorizedAccessExceptionFromAnAgeDeletion_IsCountedPerFile_AndNeverFailsTheAppend()
    {
        using TempDirectory dir = new();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ManualClock clock = new(now);
        TimeSpan age = TimeSpan.FromHours(1);
        using (JsonlAuditWriter first = JsonlHarness.NewWriter(OneLinePerFile(100L * Line, age)(dir.Path), clock, null))
        {
            for (int i = 1; i <= 3; i++)
            {
                await WriteAsync(first, i);
            }
        }

        foreach (string path in Directory.GetFiles(dir.Path, "audit-*.jsonl"))
        {
            File.SetLastWriteTimeUtc(path, now.UtcDateTime.AddDays(-2));
        }

        using JsonlAuditWriter second = new(OneLinePerFile(100L * Line, age)(dir.Path), clock, null, _ => throw new UnauthorizedAccessException("injected"));

        AuditReceipt receipt = await second.WriteAsync(TestEvents.Numbered(50), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status);
        JsonlAuditWriterStatistics s = second.GetStatistics();
        Assert.AreEqual(3, s.DeletionFailures, "an age deletion that fails does not stop the others");
        Assert.AreEqual(0, s.ExpiredFiles);
        Assert.IsTrue(s.IsDegraded);
        Assert.HasCount(4, Directory.GetFiles(dir.Path, "audit-*.jsonl"));
    }
}
