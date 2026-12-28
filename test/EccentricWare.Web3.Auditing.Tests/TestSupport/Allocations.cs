namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

internal static class Allocations
{
    /// <summary>
    /// The bytes the calling thread allocated in the smallest of twenty batches of 1,000 synchronous calls. A one-off cost (tiered JIT
    /// finishing, a lazily created runtime object) can land inside one batch, so the smallest batch is what the call itself costs.
    /// </summary>
    public static long SmallestBatch(Action<int> call)
    {
        long smallest = long.MaxValue;
        for (int batch = 0; batch < 20; batch++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
            {
                call(i);
            }

            smallest = Math.Min(smallest, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        return smallest;
    }

    /// <summary>
    /// The smallest batch of each call, to compare calls that can differ only in what they are given. They are measured in turn,
    /// for three rounds, so that a method the JIT recompiles part way through does not count against one call only. A path that
    /// throws can still differ by a few bytes for a while: assert a bound on such a path, not equality.
    /// </summary>
    public static long[] SmallestBatches(Action<int>[] calls)
    {
        long[] smallest = [.. calls.Select(_ => long.MaxValue)];
        for (int round = 0; round < 3; round++)
        {
            for (int i = 0; i < calls.Length; i++)
            {
                smallest[i] = Math.Min(smallest[i], SmallestBatch(calls[i]));
            }
        }

        return smallest;
    }
}
