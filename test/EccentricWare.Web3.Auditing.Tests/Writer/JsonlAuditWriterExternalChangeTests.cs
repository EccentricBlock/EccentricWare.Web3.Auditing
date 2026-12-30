using System.Text;
using Microsoft.Extensions.Logging;

namespace EccentricWare.Web3.Auditing.Tests.Writer;

/// <summary>
/// Another program removes, renames, truncates or replaces the file the writer has open. A write that begins afterwards and
/// returns ACCEPTED has its line in a file under its own name in the directory, and the loss of earlier lines is reported.
/// Unix only: on Windows the writer's handle does not share these operations.
/// </summary>
[TestClass]
public sealed class JsonlAuditWriterExternalChangeTests
{
    private static void RequireUnix()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows will not delete, rename or truncate a file that the writer holds open with these sharing modes.");
        }
    }

    private static JsonlHarness Harness(CapturingLogger? log = null) =>
        JsonlHarness.Create(dir => new JsonlAuditWriterOptions { DirectoryPath = dir, WriterId = "jsonl:changed", Logger = log });

    private static async Task AssertRetainedAsync(JsonlAuditWriter writer, int number)
    {
        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(number), CancellationToken.None);
        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason), $"event {number}");
    }

    // The line of the event is a whole line of exactly one audit file that is in the directory now.
    private static void AssertInAFile(JsonlHarness harness, int number)
    {
        string expected = Encoding.UTF8.GetString(JsonlHarness.ExpectedLine(TestEvents.Numbered(number))).TrimEnd('\n');
        Assert.HasCount(1, harness.AllLines().Where(line => line == expected).ToArray(), $"the line of event {number} is in a file of the directory");
    }

    public static IEnumerable<object[]> Changes => [["deleted"], ["moved away"], ["moved away, a new file at the name"], ["renamed in the directory"], ["truncated"], ["replaced by a file of the same length"]];

    private static void Change(string change, string path, string elsewhere)
    {
        switch (change)
        {
            case "deleted":
                File.Delete(path);
                break;
            case "moved away":
                File.Move(path, Path.Combine(elsewhere, "moved"));
                break;
            case "moved away, a new file at the name": // logrotate with "create"
                File.Move(path, Path.Combine(elsewhere, "moved"));
                File.WriteAllBytes(path, []);
                break;
            case "renamed in the directory":
                File.Move(path, path + ".1");
                break;
            case "truncated": // logrotate with "copytruncate"
                using (FileStream other = new(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                {
                    other.SetLength(0);
                }

                break;
            case "replaced by a file of the same length": // sed -i, or an editor that saves by renaming
                string copy = Path.Combine(elsewhere, "copy");
                File.WriteAllBytes(copy, JsonlHarness.ReadShared(path));
                File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(path).AddSeconds(-1));
                File.Move(copy, path, overwrite: true);
                break;
            default:
                Assert.Fail(change);
                break;
        }
    }

    [TestMethod]
    [DynamicData(nameof(Changes))]
    [Timeout(60_000)]
    public async Task AWriteAfterTheOpenFileChanged_IsInAFileOfTheDirectory_AndTheWriterReportsTheLoss(string change)
    {
        RequireUnix();
        using TempDirectory elsewhere = new();
        CapturingLogger log = new();
        using JsonlHarness harness = Harness(log);
        await AssertRetainedAsync(harness.Writer, 1);

        Change(change, harness.Files().Single().Path, elsewhere.Path);
        await AssertRetainedAsync(harness.Writer, 2);

        AssertInAFile(harness, 2);
        Assert.IsTrue(harness.Writer.GetStatistics().IsDegraded, "earlier lines may be lost");
        Assert.AreEqual(1, harness.Writer.GetStatistics().OpenFilesChanged);
        CapturedEntry entry = Assert.ContainsSingle(log.Entries);
        Assert.AreEqual((2000, "JsonlWriterDegraded", LogLevel.Warning), (entry.Id.Id, entry.Id.Name, entry.Level));
        Assert.AreEqual("OpenFileChanged", entry["Cause"]?.ToString());
        Assert.AreEqual("jsonl:changed", entry["WriterId"]);
        Assert.IsNull(entry["ExceptionType"]);
        DiagnosticAssertions.CarriesNothing(entry, harness.Path, "audit-", ".jsonl");

        await AssertRetainedAsync(harness.Writer, 3);
        AssertInAFile(harness, 3);
        Assert.HasCount(1, log.Entries, "the new file is left alone, so there is nothing more to report");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ARetryOfAnEventWhoseLineWasInTheChangedFile_IsWrittenAgain_NotADuplicateRetry()
    {
        RequireUnix();
        using JsonlHarness harness = Harness();
        await AssertRetainedAsync(harness.Writer, 1);
        File.Delete(harness.Files().Single().Path);

        await AssertRetainedAsync(harness.Writer, 1);

        AssertInAFile(harness, 1);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task BytesAnotherProgramAppendedToTheOpenFile_AreNotOverwritten()
    {
        RequireUnix();
        using JsonlHarness harness = Harness();
        await AssertRetainedAsync(harness.Writer, 1);
        string path = harness.Files().Single().Path;
        using (FileStream other = new(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
        {
            other.Write("appended by another program\n"u8);
        }

        byte[] before = JsonlHarness.ReadShared(path);

        await AssertRetainedAsync(harness.Writer, 2);

        CollectionAssert.AreEqual(before, JsonlHarness.ReadShared(path), "the changed file is left as it is");
        AssertInAFile(harness, 2);
        Assert.IsTrue(harness.Writer.GetStatistics().IsDegraded);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheOpenFileDeletedAfterTheLastWrite_IsReportedByDispose()
    {
        RequireUnix();
        CapturingLogger log = new();
        using JsonlHarness harness = Harness(log);
        await AssertRetainedAsync(harness.Writer, 1);
        File.Delete(harness.Files().Single().Path);

        harness.Writer.Dispose();

        Assert.IsTrue(harness.Writer.GetStatistics().IsDegraded);
        Assert.AreEqual(1, harness.Writer.GetStatistics().OpenFilesChanged);
        Assert.AreEqual("OpenFileChanged", Assert.ContainsSingle(log.Entries)["Cause"]?.ToString());
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ReadingTouchingOrChangingTheModeOfTheOpenFile_IsNotAChange()
    {
        RequireUnix();
        CapturingLogger log = new();
        using JsonlHarness harness = Harness(log);
        await AssertRetainedAsync(harness.Writer, 1);
        string path = harness.Files().Single().Path;

        for (int i = 2; i < 40; i++)
        {
            _ = JsonlHarness.ReadShared(path);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-i));
            UnixModes.Set(path, i % 2 == 0 ? UnixFileMode.UserRead : UnixModes.OwnerReadWrite);
            await AssertRetainedAsync(harness.Writer, i);
        }

        harness.Writer.Dispose();

        Assert.HasCount(1, harness.Files());
        Assert.IsFalse(harness.Writer.GetStatistics().IsDegraded);
        Assert.AreEqual(0, harness.Writer.GetStatistics().OpenFilesChanged);
        Assert.IsEmpty(log.Entries);
    }

    // The documented limit: the write extends the file back to the length the writer expects, so the next check passes.
    [TestMethod]
    [Timeout(60_000)]
    public async Task ATruncationBetweenTheCheckAndTheWrite_IsNeverReported()
    {
        RequireUnix();
        using FaultInjector faults = new();
        using JsonlHarness harness = JsonlHarness.Create(faults: faults);
        await AssertRetainedAsync(harness.Writer, 1);
        string path = harness.Files().Single().Path;
        using ManualResetEventSlim gate = new(false);
        faults.WriteGate = gate;
        await faults.WriteEntered.WaitAsync(TimeSpan.FromSeconds(20)); // the count the first write released
        Task<AuditReceipt> stuck = Task.Run(() => harness.Writer.WriteAsync(TestEvents.Numbered(2), CancellationToken.None).AsTask());
        try
        {
            Assert.IsTrue(await faults.WriteEntered.WaitAsync(TimeSpan.FromSeconds(20)), "the check is over and the write has begun");
            using FileStream other = new(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            other.SetLength(0);
        }
        finally
        {
            gate.Set();
        }

        Assert.AreEqual(AuditReceiptReason.Retained, (await stuck).Reason);
        AuditReceipt retry = await harness.Writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);
        await AssertRetainedAsync(harness.Writer, 3);
        harness.Writer.Dispose();

        byte[] bytes = harness.Files().Single().Bytes;
        int lost = JsonlHarness.ExpectedLine(TestEvents.Numbered(1)).Length;
        Assert.AreEqual(-1, bytes.AsSpan(0, lost).IndexOfAnyExcept((byte)0), "the second line sits behind NUL bytes, and the first is gone");
        Assert.IsTrue(bytes.AsSpan(lost).StartsWith(JsonlHarness.ExpectedLine(TestEvents.Numbered(2))));
        Assert.AreEqual(AuditReceiptReason.DuplicateRetry, retry.Reason, "the key of the lost line is kept");
        Assert.IsFalse(harness.Writer.GetStatistics().IsDegraded);
        Assert.AreEqual(0, harness.Writer.GetStatistics().OpenFilesChanged);
    }
}
