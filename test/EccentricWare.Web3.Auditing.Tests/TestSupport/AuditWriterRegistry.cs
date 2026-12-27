namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>
/// A writer built for a test, with whatever it needs cleaned up afterwards (a writer that holds a file, a temporary directory, a
/// connection). Dispose disposes the writer if it is disposable, then runs the cleanup.
/// </summary>
internal sealed class WriterFixture(IAuditWriter writer, Action? cleanup = null) : IDisposable
{
    public IAuditWriter Writer { get; } = writer;

    public void Dispose()
    {
        try
        {
            (Writer as IDisposable)?.Dispose();
        }
        finally
        {
            cleanup?.Invoke();
        }
    }
}

/// <summary>
/// One concrete <see cref="IAuditWriter"/> in the shipping assembly, how to build a fresh one for a test, and the durability it
/// must report. <paramref name="ImplementerType"/> is the class (the generic type definition for a generic writer).
/// <paramref name="Create"/> must configure the writer so that <see cref="OutcomeBattery.OversizedEvent"/> is over its per-event
/// limit (<see cref="OutcomeBattery.RecommendedMaxEventBytes"/>).
/// </summary>
internal sealed record WriterUnderTest(string Name, Type ImplementerType, AuditWriterDurability ExpectedDurability, Func<WriterFixture> Create);

/// <summary>
/// The table of every concrete writer the package ships. The capability tests and the <c>only-durable-writers-commit</c> test walk
/// it, and a reflection test fails for a writer type that is missing from it. When you add a writer to the package, add one
/// entry here: that is what puts the new writer under those tests.
/// </summary>
internal static class AuditWriterRegistry
{
    public static IReadOnlyList<WriterUnderTest> All { get; } =
    [
        new(
            "memory",
            typeof(MemoryAuditWriter),
            AuditWriterDurability.Volatile,
            () => new WriterFixture(TestEvents.Writer(maxEventBytes: OutcomeBattery.RecommendedMaxEventBytes, maxEvents: 3, maxTotalBytes: 1800))),
        new(
            "jsonl",
            typeof(JsonlAuditWriter),
            AuditWriterDurability.BestEffortPersistent,
            CreateJsonl),
        new(
            "ef",
            typeof(EntityFrameworkCore.EfAuditWriter<>),
            AuditWriterDurability.Durable,
            CreateEf),
        new(
            "log mirror",
            typeof(LogMirrorAuditWriter),
            AuditWriterDurability.Volatile,
            // An enabled logger that keeps the entries, so that the battery reaches ACCEPTED. The mirror has no size limit, so the
            // oversized event does not reach EventTooLarge: LogMirrorAuditWriterTests covers the receipts the battery cannot reach.
            () => new WriterFixture(new LogMirrorAuditWriter(new LogMirrorAuditWriterOptions { LoggerFactory = new CapturingLogger() }))),
    ];

    // A real SQLite file with the schema created by test code, deleted (with its pool entries) when the fixture is disposed. The
    // writer is Durable, so the capability tests build it and the outcome battery skips it: Ef/EfAuditWriterBatteryTests runs the
    // battery against it with durability verified and unverified.
    private static WriterFixture CreateEf()
    {
        SqliteFile file = new();
        try
        {
            file.CreateSchema();
            EntityFrameworkCore.EfAuditWriter<AuditTestContext> writer = new(file.NewFactory(), new EntityFrameworkCore.EfAuditWriterOptions { MaxEventBytes = OutcomeBattery.RecommendedMaxEventBytes });
            return new WriterFixture(writer, file.Dispose);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    // Small files and a small quota, so the battery also reaches rotation and quota deletion. The temporary directory is deleted
    // when the fixture is disposed, and here if the writer cannot be created.
    private static WriterFixture CreateJsonl()
    {
        TempDirectory directory = new();
        try
        {
            JsonlAuditWriter writer = new(new JsonlAuditWriterOptions
            {
                DirectoryPath = directory.Path,
                MaxEventBytes = OutcomeBattery.RecommendedMaxEventBytes,
                MaxFileBytes = 1000,
                MaxTotalBytes = 2000,
            });
            return new WriterFixture(writer, directory.Dispose);
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }

    /// <summary>Every concrete class in the shipping assembly that implements <see cref="IAuditWriter"/>, public or not.</summary>
    public static IReadOnlyList<Type> ShippedImplementers() =>
        [.. typeof(IAuditWriter).Assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IAuditWriter).IsAssignableFrom(t))];

    /// <summary>The registry key of a type: the generic type definition for a constructed generic, otherwise the type itself.</summary>
    public static Type Key(Type type) => type.IsGenericType ? type.GetGenericTypeDefinition() : type;

    /// <summary>The candidates that have no entry in <see cref="All"/>.</summary>
    public static IReadOnlyList<Type> Unregistered(IEnumerable<Type> candidates) =>
        [.. candidates.Where(c => All.All(entry => entry.ImplementerType != Key(c)))];
}
