using EccentricWare.Web3.Auditing.Tests.TestSupport;

namespace EccentricWare.Web3.Auditing.Tests;

[TestClass]
public sealed class AllocationSamplesTests
{
    // Two levels of allocation, as a PostgreSQL read has: one call of the one-row read fell in the low one and none of the
    // 50-row read did. By the minima that would be 26 B a further row; the reads cost the same.
    [TestMethod]
    public void AFewCallsInTheLowLevelOfOnePageSize_AreNotReadAsACostPerRow()
    {
        long[] oneRow = [3576, 3576, 2304, 3576, 3576];
        long[] fiftyRows = [3576, 3576, 3576, 3576, 3576];

        Assert.AreEqual((2304L, 3576L), AllocationSamples.Summarise(oneRow), "the minimum is kept as information");
        Assert.AreEqual(0d, AllocationSamples.PerFurtherRow(oneRow, 1, fiftyRows, 50));
    }

    [TestMethod]
    public void ACostThatEveryRowHas_IsReportedPerFurtherRow()
    {
        long[] oneRow = [3000, 3000, 1700];
        long[] elevenRows = [3020, 3020, 3020];

        Assert.AreEqual(2d, AllocationSamples.PerFurtherRow(oneRow, 1, elevenRows, 11));
    }
}
