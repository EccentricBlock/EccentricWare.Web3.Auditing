using System.Globalization;

namespace EccentricWare.Web3.Auditing.Tests.Documentation;

// The checks of the numbers in docs/jsonl-writer.md that are arithmetic or restate the code: the sizing example is recomputed from
// its inputs, and the event sizes the page quotes are compared with the encoder. Prose is not checked.
public sealed partial class DocumentationTests
{
    private static string Grouped(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    [TestMethod]
    public void TheJsonlSizingExample_IsRecomputedFromItsInputs()
    {
        List<string[]> rows = TableRows("docs/jsonl-writer.md", "| Quantity | Formula | Example |");
        string Cell(string quantityStart) => rows.Single(r => r[0].StartsWith(quantityStart, StringComparison.Ordinal))[2];

        // The inputs, as the page states them.
        const long eventsPerDay = 1_000_000;
        const long line = 560 + 1;
        const long maxFileBytes = 64L * 1024 * 1024;
        const long days = 14;
        const long quota = 8L * 1024 * 1024 * 1024;
        const long peakPerSecond = 50;
        const long retrySeconds = 60;
        const long waiting = JsonlAuditWriterOptions.DefaultMaxWaitingWrites;

        long bytesPerDay = eventsPerDay * line;
        Assert.AreEqual(Grouped(eventsPerDay), Cell("Events per day"));
        Assert.AreEqual(Grouped(line), Cell("Line size in bytes"));
        Assert.AreEqual(Grouped(bytesPerDay), Cell("Bytes per day"));
        Assert.AreEqual(Grouped(maxFileBytes), Cell("`MaxFileBytes` (64 MiB"));
        Assert.AreEqual(Grouped(maxFileBytes / line), Cell("Lines in a full file"));
        Assert.AreEqual(Grouped(days), Cell("Retention wanted"));
        Assert.AreEqual(Grouped((days * bytesPerDay) + (2 * maxFileBytes)), Cell("Least `MaxTotalBytes`"));
        Assert.AreEqual(Grouped(quota), Cell("`MaxTotalBytes` (8 GiB"));
        Assert.AreEqual(Grouped(quota / maxFileBytes), Cell("Files the quota holds"));
        Assert.AreEqual(Grouped((quota - (2 * maxFileBytes)) / bytesPerDay), Cell("Days kept at least"));
        Assert.AreEqual(Grouped(peakPerSecond), Cell("Peak events per second"));
        Assert.AreEqual(Grouped(retrySeconds), Cell("Longest retry delay"));
        Assert.AreEqual(Grouped(peakPerSecond * retrySeconds), Cell("`RecentKeyWindow` at least"));
        Assert.AreEqual(Grouped(waiting), Cell("Waiting places"));
        Assert.AreEqual(Math.Round(waiting / (double)peakPerSecond, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture), Cell("Seconds to fill"));

        // The page's own consistency: the chosen quota meets the stated rule, and the example holds several files.
        Assert.IsGreaterThanOrEqualTo((days * bytesPerDay) + (2 * maxFileBytes), quota, "the chosen quota must satisfy the page's formula for the retention it wants");
        Assert.IsGreaterThanOrEqualTo(10, quota / maxFileBytes, "the quota should hold several files");
    }

    [TestMethod]
    public void TheJsonlSizingText_QuotesTheEventSizesTheEncoderProduces()
    {
        string page = File.ReadAllText(Path.Combine(Root, "docs", "jsonl-writer.md"));

        Assert.Contains($"decision event used in this package's tests is {TestEvents.Numbered(0).GetCanonicalEncodedSize()} bytes", page);

        // The largest event uses non-ASCII identifiers, which need Unicode normalisation (unavailable in invariant-globalisation mode).
        // The ASCII sentence above is still checked before this skips.
        TestEnv.RequireNonAsciiIdentifiers();
        Assert.Contains($"The largest valid event is {Grouped(MaximalEvents.DecisionSize())} bytes", page);
    }
}
