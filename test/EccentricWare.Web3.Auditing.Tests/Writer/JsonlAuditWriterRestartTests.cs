using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace EccentricWare.Web3.Auditing.Tests.Writer;

/// <summary>
/// The recent-key window after a restart. The constructor rebuilds it from the newest files, so that a retry is still recognised.
/// What it reads is untrusted: it takes only a line that is exactly what the writer writes, its work is bounded by the options
/// whatever the files hold, and no file stops the writer from starting.
/// </summary>
[TestClass]
public sealed class JsonlAuditWriterRestartTests
{
    private const string Older = "audit-20260101T000000000Z-000000.jsonl";
    private const string Newer = "audit-20260102T000000000Z-000001.jsonl";

    // The bytes the constructor reads for each key of the window, at most: the longest line.
    private const int BytesPerKey = JsonlAuditWriter.LargestRecordBytes + 1;

    private static readonly int Line = TestEvents.Numbered(0).GetCanonicalEncodedSize() + 1;

    private static JsonlAuditWriterOptions Options(string directory, int window = JsonlAuditWriterOptions.DefaultRecentKeyWindow) =>
        new() { DirectoryPath = directory, RecentKeyWindow = window };

    private static Web3AuditEvent Event(int n) => TestEvents.Numbered(n);

    // The same key with other content, encoded in the same number of bytes.
    private static Web3AuditEvent Other(int n) => (EventSpec.Decision() with { EventId = $"evt-{n:D8}", RequestReference = "req:9f2d" }).Build();

    private static byte[] Lines(params Web3AuditEvent[] events) => [.. events.SelectMany(JsonlHarness.ExpectedLine)];

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    private static string Record(Web3AuditEvent entry) => ReferenceEncoder.Encode(entry);

    // Lines that are not events, each ended by a newline.
    private static byte[] Junk(int bytes)
    {
        byte[] junk = new byte[bytes];
        junk.AsSpan().Fill((byte)'x');
        for (int i = 99; i < bytes; i += 100)
        {
            junk[i] = (byte)'\n';
        }

        junk[^1] = (byte)'\n';
        return junk;
    }

    private static async Task<AuditReceiptReason> ReasonAsync(JsonlAuditWriter writer, Web3AuditEvent entry) =>
        (await writer.WriteAsync(entry, CancellationToken.None)).Reason;

    // Duplicates and conflicts write nothing and do not change the window, so ask about those first.
    private static async Task AssertHeldAsync(JsonlAuditWriter writer, params int[] events)
    {
        foreach (int n in events)
        {
            Assert.AreEqual(AuditReceiptReason.DuplicateRetry, await ReasonAsync(writer, Event(n)), $"event {n} is in the window");
        }
    }

    private static async Task AssertNotHeldAsync(JsonlAuditWriter writer, params int[] events)
    {
        foreach (int n in events)
        {
            Assert.AreEqual(AuditReceiptReason.Retained, await ReasonAsync(writer, Event(n)), $"event {n} is not in the window");
        }
    }

    [TestMethod]
    public async Task AfterARestart_ARetryOfAHeldEvent_IsADuplicateRetry_AndADifferentEventWithItsKeyIsAConflict()
    {
        using JsonlHarness harness = JsonlHarness.Create();
        Web3AuditEvent verification = (EventSpec.Verification() with { EventId = "evt-v" }).Build();
        Web3AuditEvent decision = (EventSpec.Decision() with { EventId = "evt-d", EvidenceReferences = TestEvents.LongRefs(8), FindingCodes = ["A", "B"] }).Build();
        Web3AuditEvent outcome = (EventSpec.Outcome() with { EventId = "evt-o", ParentEventId = "evt-d" }).Build();
        Web3AuditEvent[] written = [verification, decision, outcome];
        foreach (Web3AuditEvent entry in written)
        {
            await harness.Writer.WriteAsync(entry, CancellationToken.None);
        }

        long bytes = harness.BytesOnDisk();
        JsonlAuditWriter restarted = harness.Restart();

        foreach (Web3AuditEvent entry in written)
        {
            AuditReceipt receipt = await restarted.WriteAsync(entry, CancellationToken.None);
            Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry), (receipt.Status, receipt.Reason), entry.EventId);
        }

        Web3AuditEvent changed = (EventSpec.Decision() with { EventId = "evt-d", RequestReference = "req:other" }).Build();
        AuditReceipt conflict = await restarted.WriteAsync(changed, CancellationToken.None);

        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Conflict), (conflict.Status, conflict.Reason));
        Assert.AreEqual(bytes, harness.BytesOnDisk(), "nothing was written");
        JsonlAuditWriterStatistics s = restarted.GetStatistics();
        Assert.AreEqual((3L, 1L, 0L, false), (s.DuplicateRetries, s.RejectedConflicts, s.AppendedEvents, s.IsDegraded));
    }

    [TestMethod]
    public async Task TheWindowHoldsTheNewestKeysOfTheNewestFiles_AndEvictsTheOldestOfThemFirst()
    {
        static JsonlAuditWriterOptions TwoLinesPerFile(string directory, int window) =>
            new() { DirectoryPath = directory, MaxEventBytes = Line - 1, MaxFileBytes = 2 * Line, MaxTotalBytes = 100L * Line, RecentKeyWindow = window };
        using JsonlHarness harness = JsonlHarness.Create(dir => TwoLinesPerFile(dir, 256));
        for (int i = 1; i <= 7; i++)
        {
            await harness.Writer.WriteAsync(Event(i), CancellationToken.None);
        }

        Assert.HasCount(4, harness.Files(), "precondition: events 1 to 7 in four files");

        JsonlAuditWriter restarted = harness.Restart(dir => TwoLinesPerFile(dir, 3));

        await AssertHeldAsync(restarted, 7, 6, 5);
        await AssertNotHeldAsync(restarted, 4); // and writing it evicts the oldest of the three, event 5
        await AssertHeldAsync(restarted, 6, 7, 4);
        await AssertNotHeldAsync(restarted, 5);
    }

    [TestMethod]
    public async Task OfTwoLinesWithOneKey_TheNewestWins_AndTakesItsPlaceInTheWindow()
    {
        using TempDirectory dir = new();
        // Across files: event 1 changes. Within a file: event 2 changes. Event 3 is written twice, the second time after 4.
        File.WriteAllBytes(dir.Combine(Older), Lines(Event(1), Event(3)));
        File.WriteAllBytes(dir.Combine(Newer), Lines(Other(1), Event(2), Other(2), Event(4), Event(3)));
        using (JsonlAuditWriter writer = new(Options(dir.Path)))
        {
            Assert.AreEqual(AuditReceiptReason.DuplicateRetry, await ReasonAsync(writer, Other(1)));
            Assert.AreEqual(AuditReceiptReason.Conflict, await ReasonAsync(writer, Event(1)));
            Assert.AreEqual(AuditReceiptReason.DuplicateRetry, await ReasonAsync(writer, Other(2)));
            Assert.AreEqual(AuditReceiptReason.Conflict, await ReasonAsync(writer, Event(2)));
        }

        // A window of two holds the two keys written last: 3 (at its newest line) and 4.
        using JsonlAuditWriter two = new(Options(dir.Path, window: 2));
        await AssertHeldAsync(two, 3, 4);
        Assert.AreEqual(AuditReceiptReason.Retained, await ReasonAsync(two, Other(2)));
    }

    [TestMethod]
    public async Task OnlyALineThatIsExactlyWhatTheWriterWrites_IsRemembered()
    {
        using TempDirectory dir = new();
        // One line for each event from 1, none of them what the writer writes for a valid event. 0.1.0 wrote the last kind.
        byte[][] bad =
        [
            Text(Record(Event(1)) + " \n"),
            Text(Record(Event(2)) + "\r\n"),
            Text(" " + Record(Event(3)) + "\n"),
            [.. new byte[500], .. JsonlHarness.ExpectedLine(Event(4))], // what a truncation during a write leaves
            Text(Record(Event(5)).Replace("\"v\":1,", "\"v\":2,", StringComparison.Ordinal) + "\n"),
            Text(Record(Event(6))[..^1] + ",\"more\":\"x\"}\n"),
            Text(Record(Event(7))[..^20] + "\n"),
            Text(new string('x', 200_000) + Record(Event(8)) + "\n"), // a line longer than the reader holds at once
            Text(Record(Event(9)).Replace("tenant-a", "tenant-\u3164", StringComparison.Ordinal) + "\n"),
            Text(Record(Event(10)).Replace("tenant-a", "tenant-\u115F", StringComparison.Ordinal) + "\n"),
            Text(Record(Event(11)).Replace("\"observedAt\":", "\"observedAt\":999999999999999", StringComparison.Ordinal) + "\n"),
            [.. Text(Record(Event(12)))[..30], 0xFF, 0xFE, .. Text(Record(Event(12)))[30..], (byte)'\n'],
        ];
        Web3AuditEvent good = Event(100);
        File.WriteAllBytes(dir.Combine(Older), [.. Lines(good), .. bad.SelectMany(b => b), .. Text("\n\n"), .. Lines(Event(101))]);
        // And an incomplete last line, which lacks only its newline.
        File.WriteAllBytes(dir.Combine(Newer), [.. Lines(Event(102)), .. Text(Record(Event(13)))]);
        byte[] before = SHA256.HashData([.. File.ReadAllBytes(dir.Combine(Older)), .. File.ReadAllBytes(dir.Combine(Newer))]);

        using JsonlAuditWriter writer = new(Options(dir.Path));

        CollectionAssert.AreEqual(before, SHA256.HashData([.. File.ReadAllBytes(dir.Combine(Older)), .. File.ReadAllBytes(dir.Combine(Newer))]), "reading changes nothing");
        await AssertHeldAsync(writer, 100, 101, 102);
        await AssertNotHeldAsync(writer, [.. Enumerable.Range(1, 13)]);
        Assert.AreEqual(3, writer.GetStatistics().DuplicateRetries);
    }

    [TestMethod]
    public async Task LinesThatStraddleWhatIsReadAtOnce_AreAllRemembered()
    {
        using TempDirectory dir = new();
        // References of growing length, so that the boundaries between reads fall at many places in a line. Over 64 KiB in all.
        Web3AuditEvent[] events = [.. Enumerable.Range(0, 600).Select(i => (EventSpec.Decision() with { EventId = $"evt-{i:D8}", EvidenceReferences = TestEvents.LongRefs(1 + (i % 8), 20 + (i % 37)) }).Build())];
        File.WriteAllBytes(dir.Combine(Older), Lines(events));
        Assert.IsGreaterThan(4L * 64 * 1024, new FileInfo(dir.Combine(Older)).Length, "precondition");

        using JsonlAuditWriter writer = new(Options(dir.Path, window: events.Length));

        foreach (Web3AuditEvent entry in events)
        {
            Assert.AreEqual(AuditReceiptReason.DuplicateRetry, await ReasonAsync(writer, entry), entry.EventId);
        }
    }

    [TestMethod]
    public async Task TheHeadOfALongLine_EndingWhereAReadDoes_IsNotTaken()
    {
        using TempDirectory dir = new();
        byte[] line = JsonlHarness.ExpectedLine(TestEvents.Numbered(1));
        byte[] tail = new byte[64 * 1024]; // exactly the first read from the end
        tail.AsSpan().Fill((byte)'y');
        tail[^1] = (byte)'\n';
        File.WriteAllBytes(dir.Combine(Older), [.. line.AsSpan(0, line.Length - 1), .. tail]);
        using JsonlAuditWriter writer = new(Options(dir.Path));
        await AssertNotHeldAsync(writer, 1);
    }

    [TestMethod]
    public async Task NoMoreIsRead_ThanTheLongestLinesOfTheWindow()
    {
        using TempDirectory dir = new();
        // With a window of two, two longest lines are read from the end, so what lies before them is not.
        File.WriteAllBytes(dir.Combine(Newer), [.. Lines(Event(1)), .. Junk(2 * BytesPerKey), .. Lines(Event(2))]);
        using (JsonlAuditWriter writer = new(Options(dir.Path, window: 2)))
        {
            await AssertHeldAsync(writer, 2);
            await AssertNotHeldAsync(writer, 1);
        }

        foreach (string file in Directory.GetFiles(dir.Path, "audit-*.jsonl"))
        {
            File.Delete(file);
        }

        // The bytes are counted across files, and the reading stops: an older file is not read in place of what was left.
        File.WriteAllBytes(dir.Combine(Older), Lines(Event(3)));
        File.WriteAllBytes(dir.Combine(Newer), Junk(2 * BytesPerKey));
        using (JsonlAuditWriter writer = new(Options(dir.Path, window: 2)))
        {
            await AssertNotHeldAsync(writer, 3);
        }
    }

    [TestMethod]
    public async Task NoMoreIsRead_ThanTheQuota_HoweverLargeTheWindow()
    {
        using TempDirectory dir = new();
        File.WriteAllBytes(dir.Combine(Older), [.. Lines(Event(1)), .. Junk(20 * Line), .. Lines(Event(2))]);

        using JsonlAuditWriter writer = new(new JsonlAuditWriterOptions { DirectoryPath = dir.Path, MaxEventBytes = Line - 1, MaxFileBytes = Line, MaxTotalBytes = 10 * Line, RecentKeyWindow = int.MaxValue });

        await AssertHeldAsync(writer, 2);
        Assert.AreEqual(AuditReceiptReason.Retained, await ReasonAsync(writer, Event(1)), "it lies before the last MaxTotalBytes of the files");
    }

    [TestMethod]
    public async Task NoMoreFilesAreRead_ThanTheWindowHoldsKeys()
    {
        using TempDirectory dir = new();
        File.WriteAllBytes(dir.Combine(Older), Lines(Event(1)));
        File.WriteAllBytes(dir.Combine(Newer), Junk(100));
        File.WriteAllBytes(dir.Combine("audit-20260103T000000000Z-000002.jsonl"), Junk(100));
        File.WriteAllBytes(dir.Combine("audit-20260104T000000000Z-000003.jsonl"), []); // an empty file takes no place

        using (JsonlAuditWriter writer = new(Options(dir.Path, window: 3)))
        {
            await AssertHeldAsync(writer, 1);
        }

        File.Delete(dir.Combine("audit-20260104T000000000Z-000003.jsonl"));
        using JsonlAuditWriter two = new(Options(dir.Path, window: 2));
        await AssertNotHeldAsync(two, 1);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AHugeFileOfNulBytes_CostsNoMoreThanTheWindowsLines()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Setting the length of a file fills it on Windows.");
        }

        using TempDirectory dir = new();
        File.WriteAllBytes(dir.Combine(Older), Lines(Event(1)));
        using (FileStream sparse = new(dir.Combine(Newer), FileMode.CreateNew))
        {
            sparse.SetLength(1L << 36); // 64 GiB, none of it stored
        }

        Stopwatch watch = Stopwatch.StartNew();
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        using JsonlAuditWriter writer = new(Options(dir.Path));
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        watch.Stop();

        Assert.IsLessThan(1_000_000L, allocated, "the reader holds a fixed buffer, not the file or its line");
        Assert.IsLessThan(TimeSpan.FromSeconds(20), watch.Elapsed);
        Assert.AreEqual(1, writer.GetStatistics().IncompleteTailsFound);
        await AssertNotHeldAsync(writer, 1); // the window's lines were all read from the newest file
    }

    [TestMethod]
    public async Task AFileThatCannotBeRead_IsLeftOut_AndTheOthersAreRead()
    {
        if (!UnixModes.CanTestDeniedAccess)
        {
            Assert.Inconclusive("Needs Unix permissions and a process that does not bypass them.");
        }

        using TempDirectory dir = new();
        File.WriteAllBytes(dir.Combine(Older), Lines(Event(1)));
        string denied = dir.Combine(Newer);
        File.WriteAllBytes(denied, Lines(Event(2)));
        File.WriteAllBytes(dir.Combine("audit-20260103T000000000Z-000002.jsonl"), Lines(Event(3)));
        UnixModes.Set(denied, UnixFileMode.None);
        try
        {
            using JsonlAuditWriter writer = new(Options(dir.Path));

            Assert.IsFalse(writer.GetStatistics().IsDegraded, "only the newest file is judged");
            await AssertHeldAsync(writer, 1, 3);
            await AssertNotHeldAsync(writer, 2);
        }
        finally
        {
            UnixModes.Set(denied, UnixModes.OwnerReadWrite);
        }
    }

    [TestMethod]
    public async Task ALineBehindALink_IsNotInTheDirectory_AndIsNotRemembered()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Creating a symbolic link needs a privilege on Windows.");
        }

        using TempDirectory elsewhere = new(); // declared first, so it outlives the link that leads into it
        using TempDirectory dir = new();
        string target = elsewhere.Combine("audit-file-kept-somewhere-else");
        File.WriteAllBytes(target, Lines(Event(1)));
        File.CreateSymbolicLink(dir.Combine(Older), target);
        File.WriteAllBytes(dir.Combine(Newer), Lines(Event(2)));

        using JsonlAuditWriter writer = new(Options(dir.Path));

        await AssertHeldAsync(writer, 2);
        await AssertNotHeldAsync(writer, 1);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task PipesAndLinksToThem_AmongTheOlderFiles_AreNotOpened()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Needs Unix named pipes.");
        }

        using TempDirectory elsewhere = new(); // declared first, so it outlives the link that leads into it
        using TempDirectory dir = new();
        string pipe = elsewhere.Combine("pipe");
        foreach (string path in new[] { pipe, dir.Combine("audit-20260101T000000000Z-000001.jsonl") })
        {
            using Process mkfifo = Process.Start("mkfifo", [path]);
            await mkfifo.WaitForExitAsync();
            Assert.AreEqual(0, mkfifo.ExitCode);
        }

        File.WriteAllBytes(dir.Combine(Older), Lines(Event(1)));
        File.CreateSymbolicLink(dir.Combine("audit-20260101T000000000Z-000002.jsonl"), pipe);
        File.WriteAllBytes(dir.Combine("audit-20260101T000000000Z-000003.jsonl"), Lines(Event(2)));

        using JsonlAuditWriter writer = new(Options(dir.Path));

        await AssertHeldAsync(writer, 1, 2);
    }

    [TestMethod]
    public async Task ALineOverTheCurrentEventLimit_IsStillRemembered_AsTheRunningWriterWouldHold()
    {
        using TempDirectory dir = new();
        Web3AuditEvent big = (EventSpec.Decision() with { EventId = "evt-big", EvidenceReferences = TestEvents.LongRefs(8) }).Build();
        File.WriteAllBytes(dir.Combine(Older), Lines(big));

        using JsonlAuditWriter writer = new(new JsonlAuditWriterOptions { DirectoryPath = dir.Path, MaxEventBytes = big.GetCanonicalEncodedSize() - 1 });

        Assert.AreEqual(AuditReceiptReason.DuplicateRetry, await ReasonAsync(writer, big));
    }

    [TestMethod]
    public async Task AWholeLineLeftByAFailedWrite_IsRememberedAtTheNextStart_AndAPartialOneIsNot()
    {
        using FaultInjector faults = new();
        faults.FaultWrite(1, StreamFault.FullWriteThenThrow);
        faults.FaultWrite(2, StreamFault.PartialWriteThenThrow);
        using JsonlHarness harness = JsonlHarness.Create(faults: faults);
        Assert.AreEqual(AuditReceiptStatus.Unknown, (await harness.Writer.WriteAsync(Event(1), CancellationToken.None)).Status);
        Assert.AreEqual(AuditReceiptStatus.Unknown, (await harness.Writer.WriteAsync(Event(2), CancellationToken.None)).Status);

        JsonlAuditWriter restarted = harness.Restart();

        await AssertHeldAsync(restarted, 1);
        await AssertNotHeldAsync(restarted, 2);
    }

    [TestMethod]
    public async Task AKeyReadAtStart_IsForgottenWithItsFile_ByTheQuotaAndByAge()
    {
        static JsonlAuditWriterOptions OneLinePerFile(string directory, long total, TimeSpan age) =>
            new() { DirectoryPath = directory, MaxEventBytes = Line - 1, MaxFileBytes = Line, MaxTotalBytes = total, MaxFileAge = age };
        ManualClock clock = new(DateTimeOffset.UtcNow);
        using JsonlHarness harness = JsonlHarness.Create(dir => OneLinePerFile(dir, 100L * Line, TimeSpan.FromHours(1)), clock: clock);
        for (int i = 1; i <= 4; i++)
        {
            await harness.Writer.WriteAsync(Event(i), CancellationToken.None);
        }

        // Room for three closed files and the current one.
        JsonlAuditWriter restarted = harness.Restart(dir => OneLinePerFile(dir, 4L * Line, TimeSpan.FromHours(1)));
        await AssertHeldAsync(restarted, 1, 2, 3, 4); // until a rotation, every line is on disk

        await AssertNotHeldAsync(restarted, 5); // its rotation takes event 1's file for the quota
        File.SetLastWriteTimeUtc(harness.Files()[2].Path, clock.GetUtcNow().UtcDateTime - TimeSpan.FromHours(2));
        await AssertNotHeldAsync(restarted, 6); // and this one expires event 4's file

        await AssertHeldAsync(restarted, 2, 3, 5, 6);
        Assert.AreEqual((1L, 1L), (restarted.GetStatistics().ExpiredFiles, restarted.GetStatistics().QuotaDeletedFiles));
        await AssertNotHeldAsync(restarted, 4, 1);
    }
}
