namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>FNV-1a 64-bit, written independently of the library from the published constants.</summary>
internal static class Fnv
{
    public static ulong Hash64(ReadOnlySpan<byte> data)
    {
        ulong hash = 14695981039346656037UL; // 0xcbf29ce484222325
        foreach (byte b in data)
        {
            hash ^= b;
            hash *= 1099511628211UL; // 0x100000001b3
        }

        return hash;
    }
}
