using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using EccentricWare.Web3.Auditing.Tests.Ef.CompiledModel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Infrastructure.Internal;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Scaffolding;
using Microsoft.EntityFrameworkCore.Sqlite.Design.Internal;
using Microsoft.Extensions.DependencyInjection;

#pragma warning disable EF1001 // The provider's design-time services are public types in an Internal namespace; only tests use them.

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// A host context of its own for the compiled model: EF Core finds a compiled model by the context type, through an assembly
/// attribute, so one generated for a context the other tests use would change them all.
/// </summary>
internal sealed class CompiledHostContext(DbContextOptions<CompiledHostContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.AddWeb3Auditing();
    }
}

/// <summary>
/// A host's compiled model: the files under <c>Ef/CompiledModel</c> are what EF Core's tooling writes from the model, checked byte
/// for byte (<c>AUDITING_UPDATE_GENERATED=1</c> writes them), and the writer and reader work with it.
/// </summary>
[TestClass]
public sealed class EfCompiledModelTests
{
    internal const string ReadInChild = "read-compiled-model";

    private const string Folder = "test/EccentricWare.Web3.Auditing.Tests/Ef/CompiledModel/";

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [Timeout(60_000)]
    public void TheCompiledModel_IsExactlyWhatTheToolingWritesFromTheModel()
    {
        // Built without the compiled model, or the comparison would be of the files with themselves.
        using CompiledHostContext context = new(new DbContextOptionsBuilder<CompiledHostContext>()
            .UseSqlite("Data Source=unused.db")
            .ReplaceService<IModelCacheKeyFactory, DesignOnly>()
            .Options);
        ServiceCollection services = new();
        services.AddEntityFrameworkDesignTimeServices();
        services.AddDbContextDesignTimeServices(context);
        new SqliteDesignTimeServices().ConfigureDesignTimeServices(services);
        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();
        CompiledModelCodeGenerationOptions options = new()
        {
            ContextType = typeof(CompiledHostContext),
            ModelNamespace = "EccentricWare.Web3.Auditing.Tests.Ef.CompiledModel",
            Language = "C#",
            UseNullableReferenceTypes = true,
        };
        IReadOnlyCollection<Microsoft.EntityFrameworkCore.Scaffolding.ScaffoldedFile> files = scope.ServiceProvider
            .GetRequiredService<ICompiledModelCodeGeneratorSelector>()
            .Select(options)
            .GenerateModel(BuildModel(context), options);

        Assert.IsGreaterThanOrEqualTo(3, files.Count);
        string[] names = [.. files.Select(f => Path.GetFileName(f.Path)).Order(StringComparer.Ordinal)];
        // All files are written before the first comparison, which in rewrite mode ends the test.
        if (AuditSqlScripts.Rewrites(Environment.GetEnvironmentVariable(AuditSqlScripts.UpdateVariable), Environment.GetEnvironmentVariable("GITHUB_ACTIONS")))
        {
            Directory.CreateDirectory(Path.Combine(BuildInputPaths.Root, Folder));
            foreach (Microsoft.EntityFrameworkCore.Scaffolding.ScaffoldedFile file in files)
            {
                File.WriteAllText(Path.Combine(BuildInputPaths.Root, Folder, Path.GetFileName(file.Path)), Stable(file.Code));
            }
        }

        foreach (Microsoft.EntityFrameworkCore.Scaffolding.ScaffoldedFile file in files)
        {
            AuditSqlScripts.CompareOrUpdate(Folder + Path.GetFileName(file.Path), Stable(file.Code));
        }

        CollectionAssert.AreEqual(
            names,
            Directory.GetFiles(Path.Combine(BuildInputPaths.Root, Folder)).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray(),
            "no file is left over from an older model");
    }

    // The tooling draws a new model ID on every run; a fixed one stands for it, so that the files can be compared.
    private static string Stable(string code) => System.Text.RegularExpressions.Regex.Replace(
        code.ReplaceLineEndings("\n"), "new Guid\\(\"[0-9a-f-]{36}\"\\)", "new Guid(\"11111111-2222-3333-4444-555555555555\")");

    // The model as design time sees it, built from OnModelCreating even though a compiled model is in the assembly.
    private static IModel BuildModel(CompiledHostContext context)
    {
        IModel model = context.GetService<IDesignTimeModel>().Model;
        Assert.IsNotInstanceOfType<CompiledHostContextModel>(model);
        return model;
    }

    private sealed class DesignOnly : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => (context.GetType(), designTime);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheWriterAndTheReader_WorkWithACompiledModel()
    {
        await using SqliteReadHost host = new();
        DbContextOptions<CompiledHostContext> options = new DbContextOptionsBuilder<CompiledHostContext>()
            .UseSqlite(host.ConnectionString)
            .UseModel(CompiledHostContextModel.Instance)
            .Options;
        Factory factory = new(options);
        using (CompiledHostContext context = factory.CreateDbContext())
        {
            Assert.AreSame(CompiledHostContextModel.Instance, context.Model);
        }

        EfAuditWriter<CompiledHostContext> writer = new(factory, new EfAuditWriterOptions());
        EfAuditReader<CompiledHostContext> reader = new(factory, new EfAuditReaderOptions());
        Web3AuditEvent entry = ReadEvents.Decision("tenant-a", "evt-1", at: 1, parent: "evt-0");

        Assert.AreEqual(AuditReceiptReason.Retained, (await writer.WriteAsync(entry, TestContext.CancellationToken)).Reason);
        Assert.AreEqual(AuditReceiptReason.DuplicateRetry, (await writer.WriteAsync(entry, TestContext.CancellationToken)).Reason, "the resolution read ran");
        using AuditRowPage rows = await reader.ReadRowsByTimeAsync("tenant-a", ReadEvents.At(0), ReadEvents.At(10), cancellationToken: TestContext.CancellationToken);
        AuditEventPage point = await reader.ReadEventAsync("tenant-a", "evt-1", TestContext.CancellationToken);
        AuditEventPage page = await reader.ReadEventsByOperationAsync("tenant-a", "op-1", cancellationToken: TestContext.CancellationToken);

        Assert.AreEqual("evt-1", rows[0].GetEventId());
        Assert.AreEqual(entry, Assert.ContainsSingle(point.Events));
        Assert.AreEqual(entry, Assert.ContainsSingle(page.Events));
    }

    // This model is what a host gets without the Native AOT option: it stores no type mapping, and where dynamic code is unsupported,
    // as under Native AOT, none can be built. The runtime reads that switch once per process, so the reads run in a child process whose
    // runtimeconfig turns it off. Its first two lines show that the state was reached.
    [TestMethod]
    [Timeout(120_000)]
    public async Task WithoutDynamicCode_TheReaderStillReadsWithTheCompiledModel()
    {
        await using SqliteReadHost host = new();
        await host.SeedAsync([ReadEvents.Decision("tenant-a", "evt-1")], TestContext.CancellationToken);
        using TempDirectory directory = new();
        string tests = typeof(EfCompiledModelTests).Assembly.Location;
        JsonNode config = JsonNode.Parse(File.ReadAllText(Path.ChangeExtension(tests, ".runtimeconfig.json")))!;
        config["runtimeOptions"]!["configProperties"]!["System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported"] = false;
        string configPath = Path.Combine(directory.Path, "without-dynamic-code.runtimeconfig.json");
        File.WriteAllText(configPath, config.ToJsonString());

        // The dotnet of the runtime the tests run on, three folders above shared/Microsoft.NETCore.App/<version>.
        string dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        (int exit, string output, string error) = await TestProcess.RunAsync(dotnet, ["exec", "--runtimeconfig", configPath, tests, ReadInChild, host.ConnectionString]);

        Assert.AreEqual(0, exit, error);
        CollectionAssert.AreEqual(
            new[] { "dynamic code: False", "type mapping: InvalidOperationException", "rows: Success evt-1", "events: Success evt-1" },
            output.ReplaceLineEndings("\n").TrimEnd().Split('\n'));
    }

    // What the child process of the test above does.
    internal static async Task ReadAndReportAsync(string connectionString)
    {
        Factory factory = new(new DbContextOptionsBuilder<CompiledHostContext>()
            .UseSqlite(connectionString)
            .UseModel(CompiledHostContextModel.Instance)
            .Options);
        Console.WriteLine($"dynamic code: {RuntimeFeature.IsDynamicCodeSupported}");
        using (CompiledHostContext context = factory.CreateDbContext())
        {
            IProperty scope = context.Model.FindEntityType(typeof(Web3AuditRecord))!.FindProperty(nameof(Web3AuditRecord.Scope))!;
            try
            {
                scope.GetTypeMapping();
                Console.WriteLine("type mapping: built");
            }
            catch (InvalidOperationException)
            {
                Console.WriteLine("type mapping: InvalidOperationException");
            }
        }

        EfAuditReader<CompiledHostContext> reader = new(factory, new EfAuditReaderOptions());
        using AuditRowPage rows = await reader.ReadRowAsync("tenant-a", "evt-1");
        Console.WriteLine($"rows: {rows.Status} {(rows.Count == 1 ? rows[0].GetEventId() : "none")}");
        AuditEventPage events = await reader.ReadEventAsync("tenant-a", "evt-1");
        Console.WriteLine($"events: {events.Status} {(events.Events is [Web3AuditEvent single] ? single.EventId : "none")}");
    }

    private sealed class Factory(DbContextOptions<CompiledHostContext> options) : IDbContextFactory<CompiledHostContext>
    {
        public CompiledHostContext CreateDbContext() => new(options);
    }
}
