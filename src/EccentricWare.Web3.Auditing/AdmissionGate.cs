namespace EccentricWare.Web3.Auditing;

/// <summary>
/// Lets at most <c>limit</c> callers be inside at once and refuses the rest without waiting. Entering costs one compare-and-swap
/// and nothing is allocated. It is a value that changes: keep it in a field that is not read-only and never copy it. The default
/// value admits nobody.
/// </summary>
internal struct AdmissionGate(int limit)
{
    private readonly int _limit = limit;
    private int _inside;

    // The callers that have entered and not left.
    internal int Inside => Volatile.Read(ref _inside);

    // True when the caller may proceed. It then calls Leave exactly once, however its call ends.
    internal bool TryEnter()
    {
        int current = Volatile.Read(ref _inside);
        while (current < _limit)
        {
            int seen = Interlocked.CompareExchange(ref _inside, current + 1, current);
            if (seen == current)
            {
                return true;
            }

            current = seen;
        }

        return false;
    }

    internal void Leave() => Interlocked.Decrement(ref _inside);
}
