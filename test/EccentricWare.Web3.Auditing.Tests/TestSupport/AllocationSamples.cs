namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>
/// How the read benchmarks judge the allocation of single calls; the benchmark project compiles this file too. A read's
/// allocation has two levels about 1.3 KiB apart, and one page size can reach the lower one in a few calls when another never
/// does, so the difference of two minima can read as a cost per row that is not there. The median is the figure to judge by. A whole
/// run of one case can sit on the higher level, median and all: repeat a measurement before believing a surprising figure.
/// </summary>
internal static class AllocationSamples
{
    /// <summary>The smallest sample, for information only, and the median (the upper one of an even number of samples).</summary>
    public static (long Minimum, long Median) Summarise(ReadOnlySpan<long> samples)
    {
        long[] sorted = samples.ToArray();
        Array.Sort(sorted);
        return (sorted[0], sorted[sorted.Length / 2]);
    }

    /// <summary>What each further row costs, from the medians of the same read at two page sizes.</summary>
    public static double PerFurtherRow(ReadOnlySpan<long> fewer, int fewerRows, ReadOnlySpan<long> more, int moreRows) =>
        (double)(Summarise(more).Median - Summarise(fewer).Median) / (moreRows - fewerRows);
}
