using System.Text;

namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>
/// A clock a test moves by hand. The writer reads it for file names and for age expiry, and the writers and reader read its
/// timestamps to space their log entries and time reads.
/// </summary>
internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private static readonly TimeZoneInfo OffsetZone = TimeZoneInfo.CreateCustomTimeZone("test-plus-5-30", new TimeSpan(5, 30, 0), "test", "test");

    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    // A local zone that is not UTC, so code that formats the clock's local time instead of its UTC time shows up in a file name.
    public override TimeZoneInfo LocalTimeZone => OffsetZone;

    public void Advance(TimeSpan by) => _now += by;

    private int _timestampsRead;

    /// <summary>How many timestamps were read.</summary>
    public int TimestampsRead => Volatile.Read(ref _timestampsRead);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        Interlocked.Increment(ref _timestampsRead);
        return _now.UtcTicks;
    }
}

/// <summary>One audit file as a reader sees it.</summary>
internal sealed record AuditFileView(string Name, string Path, byte[] Bytes)
{
    /// <summary>The complete lines (each ended by a newline), without the newline. An incomplete last line is not included.</summary>
    public IReadOnlyList<byte[]> CompleteLines()
    {
        List<byte[]> lines = [];
        int start = 0;
        for (int i = 0; i < Bytes.Length; i++)
        {
            if (Bytes[i] == (byte)'\n')
            {
                lines.Add(Bytes[start..i]);
                start = i + 1;
            }
        }

        return lines;
    }

    /// <summary>True when the file is empty or ends with a newline.</summary>
    public bool EndsComplete => Bytes.Length == 0 || Bytes[^1] == (byte)'\n';
}

/// <summary>
/// A writer, its temporary directory and the optional clock and fault seam, disposed together in the right order whatever the
/// test did. Create it in a <c>using</c> declaration.
/// </summary>
internal sealed class JsonlHarness : IDisposable
{
    private JsonlHarness(TempDirectory directory, ManualClock clock, FaultInjector? faults, JsonlAuditWriter writer)
    {
        Directory = directory;
        Clock = clock;
        Faults = faults;
        Writer = writer;
    }

    public TempDirectory Directory { get; }

    public ManualClock Clock { get; }

    public FaultInjector? Faults { get; }

    public JsonlAuditWriter Writer { get; private set; }

    /// <summary>The directory path the writer was given.</summary>
    public string Path => Directory.Path;

    /// <summary>
    /// Creates a writer over a fresh temporary directory. <paramref name="configure"/> receives the directory path and returns the
    /// options. With <paramref name="faults"/> the writer opens and deletes files through it.
    /// </summary>
    public static JsonlHarness Create(Func<string, JsonlAuditWriterOptions>? configure = null, FaultInjector? faults = null, ManualClock? clock = null)
    {
        TempDirectory directory = new();
        try
        {
            ManualClock actualClock = clock ?? new ManualClock(DateTimeOffset.UtcNow);
            JsonlAuditWriter writer = NewWriter(configure?.Invoke(directory.Path) ?? new JsonlAuditWriterOptions { DirectoryPath = directory.Path }, actualClock, faults);
            return new JsonlHarness(directory, actualClock, faults, writer);
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }

    /// <summary>Creates a writer over the same directory, as a restart would. The previous writer must have been disposed.</summary>
    public JsonlAuditWriter Restart(Func<string, JsonlAuditWriterOptions>? configure = null)
    {
        Writer.Dispose();
        Writer = NewWriter(configure?.Invoke(Path) ?? new JsonlAuditWriterOptions { DirectoryPath = Path }, Clock, Faults);
        return Writer;
    }

    public static JsonlAuditWriter NewWriter(JsonlAuditWriterOptions options, TimeProvider clock, FaultInjector? faults) =>
        new(options, clock, faults is null ? null : faults.Open, faults is null ? null : faults.Delete);

    /// <summary>The audit files in the directory, oldest first, read the way an independent reader would (sharing with the writer).</summary>
    public IReadOnlyList<AuditFileView> Files() => ReadFiles(Path);

    public static IReadOnlyList<AuditFileView> ReadFiles(string directory) =>
        [.. System.IO.Directory.EnumerateFiles(directory, "audit-*.jsonl")
            .Order(StringComparer.Ordinal)
            .Select(p => new AuditFileView(System.IO.Path.GetFileName(p), p, ReadShared(p)))];

    public static byte[] ReadShared(string path)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using MemoryStream copy = new();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>Every complete line of every file, in file order, as text.</summary>
    public IReadOnlyList<string> AllLines() =>
        [.. Files().SelectMany(f => f.CompleteLines()).Select(Encoding.UTF8.GetString)];

    /// <summary>The sum of the sizes of the audit files on disk (not the lock file).</summary>
    public long BytesOnDisk() => Files().Sum(f => (long)f.Bytes.Length);

    /// <summary>The canonical record of an event followed by a newline, as the reference encoder writes it.</summary>
    public static byte[] ExpectedLine(Web3AuditEvent entry) => Encoding.UTF8.GetBytes(ReferenceEncoder.Encode(entry) + "\n");

    public void Dispose()
    {
        try
        {
            Writer.Dispose();
        }
        finally
        {
            try
            {
                Faults?.Dispose();
            }
            finally
            {
                Directory.Dispose();
            }
        }
    }
}
