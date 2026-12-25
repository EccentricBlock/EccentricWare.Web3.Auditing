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
}
