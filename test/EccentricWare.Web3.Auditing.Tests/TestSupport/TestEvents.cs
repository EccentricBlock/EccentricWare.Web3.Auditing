namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

internal static class TestEvents
{
    /// <summary>A valid decision with the given ID. Every ID of the same length encodes to the same size.</summary>
    public static Web3AuditEvent Decision(string eventId, string scope = "tenant-a") =>
        (EventSpec.Decision() with { EventId = eventId, Scope = scope }).Build();

    /// <summary>A valid decision with a numbered ID such as <c>evt-00042</c>, so sizes stay equal.</summary>
    public static Web3AuditEvent Numbered(int n, string scope = "tenant-a") => Decision($"evt-{n:D8}", scope);

    /// <summary>Distinct long references (default 60 bytes each) built from a non-hex filler, to inflate an event.</summary>
    public static string[] LongRefs(int count, int length = 60) =>
        Enumerable.Range(0, count).Select(i => $"r{i}:".PadRight(length, 'z')).ToArray();

    public static MemoryAuditWriter Writer(int maxEventBytes = 4096, int maxEvents = 256, int maxTotalBytes = 1024 * 1024, string? writerId = null) =>
        new(new MemoryAuditWriterOptions { MaxEventBytes = maxEventBytes, MaxEvents = maxEvents, MaxTotalBytes = maxTotalBytes, WriterId = writerId });
}
