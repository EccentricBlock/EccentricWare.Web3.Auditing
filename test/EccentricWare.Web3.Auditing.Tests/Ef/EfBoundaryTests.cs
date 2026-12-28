using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Xml.Linq;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// The boundaries around the EF code: no non-EF type depends on EF Core (so the EF code can later move to its own package), the
/// package defines no context and never creates a schema, the Sqlite provider is not a dependency, no <c>Task.Run</c>, and the
/// trim and Native AOT annotations are exactly where the decision put them.
/// </summary>
[TestClass]
public sealed class EfBoundaryTests
{
    private const string EfNamespace = "EccentricWare.Web3.Auditing.EntityFrameworkCore";

    private static readonly string[] EfAssemblies = ["Microsoft.EntityFrameworkCore"];

    private static readonly Assembly Shipped = typeof(Web3AuditEvent).Assembly;

    private static bool InEfNamespace(Type type) => type.Namespace is not null && (type.Namespace == EfNamespace || type.Namespace.StartsWith(EfNamespace + ".", StringComparison.Ordinal));

    // GetTypes includes internal, nested and compiler-generated types (async state machines, closures).
    private static Type[] NonEfTypes() => [.. Shipped.GetTypes().Where(t => !InEfNamespace(t) && !(t.DeclaringType is not null && InEfNamespace(t.DeclaringType)))];

    private static Type[] EfTypes() => [.. Shipped.GetTypes().Where(InEfNamespace)];

    // ---- no EF Core type outside the EF namespace ----

    [TestMethod]
    [Timeout(60_000)]
    public void NoTypeOutsideTheEfNamespace_ReferencesAnEfCoreType_PublicOrInternal()
    {
        Type[] types = NonEfTypes();
        Assert.IsGreaterThan(30, types.Length, "the scan must see the whole non-EF surface, including internal and generated types");
        Assert.IsTrue(types.Any(t => !t.IsVisible), "internal types are scanned too");
        Assert.IsTrue(types.Any(t => t.Name.Contains('<', StringComparison.Ordinal)), "compiler-generated types are scanned too");

        List<string> offenders = [.. types.SelectMany(t => ReferenceScanner.References(t, EfAssemblies))];

        Assert.IsEmpty(offenders, "a type outside " + EfNamespace + " depends on EF Core:" + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheEfNamespace_HoldsTheEfTypes_AndTheScanSeesTheirEfReferences()
    {
        // Proves the scan can see EF references in the shipping assembly: the EF types use EF Core heavily.
        Type[] types = EfTypes();
        Assert.IsNotEmpty(types);

        Assert.IsTrue(types.Any(t => ReferenceScanner.References(t, EfAssemblies).Count > 0), "the EF types do refer to EF Core, so a scan that finds none is broken");
        Assert.IsTrue(ReferenceScanner.References(typeof(EfAuditWriter<>), EfAssemblies).Any(r => r.Contains("IDbContextFactory", StringComparison.Ordinal)));
    }

    // The scan is only worth anything if it fails for each kind of reference. Each canary has exactly one kind.
    private sealed class CleanCanary
    {
        private readonly List<string> _names = [];

        public int Count() => _names.Count;
    }

    private sealed class FieldCanary
    {
#pragma warning disable CS0169
        private readonly DbContext? _field;
#pragma warning restore CS0169
    }

    private sealed class PropertyCanary
    {
        public DbContextOptions? Options { get; set; }
    }

    private sealed class BaseCanary : DbContext;

    private sealed class InterfaceCanary : IDbContextFactory<DbContext>
    {
        public DbContext CreateDbContext() => throw new NotSupportedException();
    }

    private sealed class ReturnCanary
    {
        public static DbContext? Make() => null;
    }

    private sealed class ParameterCanary
    {
        public static void Take(ModelBuilder builder) => GC.KeepAlive(builder);
    }

    private sealed class GenericArgumentCanary
    {
        public static List<DbContext>? Contexts() => null;
    }

    private sealed class ArrayCanary
    {
        public static DbContext[]? Contexts() => null;
    }

    [Keyless]
    private sealed class AttributeCanary;

    private sealed class LocalCanary
    {
        public static int Count(object value)
        {
            DbContextOptionsBuilder? builder = value as DbContextOptionsBuilder;
            return builder is null ? 0 : 1;
        }
    }

    private sealed class CallCanary
    {
        public static bool Call() => EF.Functions is not null;
    }

    private sealed class CatchCanary
    {
        public static void Catch()
        {
            try
            {
                GC.KeepAlive(null);
            }
            catch (DbUpdateException)
            {
            }
        }
    }

    private sealed class TokenCanary
    {
        public static Type Token() => typeof(DbContext);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheScan_FlagsEveryKindOfEfReference_AndNothingElse()
    {
        Assert.IsEmpty(ReferenceScanner.References(typeof(CleanCanary), EfAssemblies), "a type with no EF reference is clean");

        foreach ((Type canary, string kind) in new (Type, string)[]
        {
            (typeof(FieldCanary), "field"), (typeof(PropertyCanary), "property"), (typeof(BaseCanary), "base type"), (typeof(InterfaceCanary), "interface"),
            (typeof(ReturnCanary), "return type"), (typeof(ParameterCanary), "parameter"), (typeof(GenericArgumentCanary), "generic argument"),
            (typeof(ArrayCanary), "array element"), (typeof(AttributeCanary), "attribute"), (typeof(LocalCanary), "local variable or cast"),
            (typeof(CallCanary), "call"), (typeof(CatchCanary), "catch clause"), (typeof(TokenCanary), "ldtoken"),
        })
        {
            Assert.IsNotEmpty(ReferenceScanner.References(canary, EfAssemblies), $"the scan missed a {kind} reference");
        }
    }

    // ---- what the EF code must not do ----

    [TestMethod]
    [Timeout(60_000)]
    public void ThePackage_DefinesNoDbContext_SoTheHostOwnsItsModelAndMigrations()
    {
        Type[] contexts = [.. Shipped.GetTypes().Where(t => typeof(DbContext).IsAssignableFrom(t))];

        Assert.IsEmpty(contexts, string.Join(", ", contexts.Select(t => t.FullName)));
    }

    // A task, a thread or a timer of the package's own. The read timeout is a CancellationTokenSource constructed with a delay, whose
    // timer is the runtime's: constructing it is allowed, and CancelAfter, which would add a second way, is not.
    private static bool StartsWork(MemberInfo used)
    {
        string name = used.Name;
        string owner = used.DeclaringType?.FullName ?? string.Empty;
        return (owner == typeof(Task).FullName && name is "Run" or "get_Factory" or "Delay")
            || (owner == typeof(TaskFactory).FullName && name is "StartNew")
            || owner == typeof(ThreadPool).FullName
            || (owner == typeof(Thread).FullName && name == ".ctor")
            || owner == typeof(Parallel).FullName
            || owner == typeof(System.Threading.Timer).FullName
            || owner == "System.Timers.Timer"
            || owner == typeof(PeriodicTimer).FullName
            || (owner == typeof(TimeProvider).FullName && name == "CreateTimer")
            || (owner == typeof(CancellationTokenSource).FullName && name == "CancelAfter");
    }

    private sealed class TimerCanary
    {
        public static void Start(CancellationTokenSource source, TimeProvider time)
        {
            source.CancelAfter(1);
            _ = Task.Delay(1);
            _ = Task.Run(() => { });
            using System.Threading.Timer timer = new(_ => { });
            using PeriodicTimer periodic = new(TimeSpan.FromSeconds(1));
            using ITimer other = time.CreateTimer(_ => { }, null, TimeSpan.Zero, TimeSpan.Zero);
            using System.Timers.Timer old = new();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheWorkScan_FlagsATaskAndEveryKindOfTimer()
    {
        string[] found = [.. ReferenceScanner.UsedMembers(typeof(TimerCanary)).Where(StartsWork).Select(m => m.DeclaringType!.Name + "." + m.Name).Distinct()];

        foreach (string expected in new[] { "CancellationTokenSource.CancelAfter", "Task.Delay", "Task.Run", "Timer..ctor", "PeriodicTimer..ctor", "TimeProvider.CreateTimer" })
        {
            Assert.Contains(expected, found);
        }

        Assert.IsTrue(
            ReferenceScanner.UsedMembers(typeof(TimerCanary)).Any(m => m.DeclaringType == typeof(System.Timers.Timer) && StartsWork(m)),
            "the scan missed System.Timers.Timer");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheEfCode_NeverCreatesAMigratesOrDeletesASchema_AndNeverStartsATaskOrThread()
    {
        string[] forbiddenMethods = ["EnsureCreated", "EnsureCreatedAsync", "EnsureDeleted", "EnsureDeletedAsync", "Migrate", "MigrateAsync", "ExecuteSqlRaw", "ExecuteSqlRawAsync", "ExecuteSql", "ExecuteSqlAsync", "GenerateCreateScript", "EnableSensitiveDataLogging"];
        List<string> offenders = [];
        foreach (Type type in EfTypes())
        {
            foreach (MemberInfo used in ReferenceScanner.UsedMembers(type))
            {
                string name = used.Name;
                string owner = used.DeclaringType?.FullName ?? string.Empty;
                if (forbiddenMethods.Contains(name))
                {
                    offenders.Add($"{type.FullName} calls {owner}.{name}");
                }

                if (StartsWork(used))
                {
                    offenders.Add($"{type.FullName} starts work or a timer with {owner}.{name}");
                }
            }
        }

        Assert.IsEmpty(offenders, string.Join(Environment.NewLine, offenders));
        Assert.IsTrue(
            EfTypes().SelectMany(ReferenceScanner.UsedMembers).Any(m => m.Name == "SaveChangesAsync"),
            "the scan must see the writer's own calls, or a clean result proves nothing");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheShippingAssembly_DoesNotReferenceTheSqliteProviderOrAnyOtherProvider()
    {
        string[] references = [.. Shipped.GetReferencedAssemblies().Select(a => a.Name ?? string.Empty)];

        Assert.IsEmpty(references.Where(r => r.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) || r.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) || r.Contains("SqlClient", StringComparison.OrdinalIgnoreCase) || r.Contains("InMemory", StringComparison.OrdinalIgnoreCase)).ToArray());
        Assert.Contains("Microsoft.EntityFrameworkCore", references, "the EF code does use EF Core");
        Assert.Contains("Microsoft.EntityFrameworkCore.Relational", references, "and its relational extensions");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheSqliteProviderIsATestAndBenchmarkDependencyOnly()
    {
        string root = BuildInputPaths.Root;
        foreach (string project in Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories).Where(p => !BuildInputPaths.IsExcluded(root, p)))
        {
            bool referencesSqlite = XDocument.Load(project).Descendants().Any(e => e.Name.LocalName == "PackageReference" && e.Attribute("Include")?.Value.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true);
            // The benchmark project measures the EF writer on a real SQLite file, so it uses the same approved test-and-benchmark pin.
            bool mayReference = Path.GetFileName(project) is "EccentricWare.Web3.Auditing.Tests.csproj" or "EccentricWare.Web3.Auditing.Benchmarks.csproj";
            Assert.AreEqual(mayReference, referencesSqlite, $"{Path.GetRelativePath(root, project)}: only the test and benchmark projects may reference the Sqlite provider");
        }
    }

    // ---- trim and Native AOT annotations ----

    private static readonly Type[] RequiresAttributes = [typeof(RequiresUnreferencedCodeAttribute), typeof(RequiresDynamicCodeAttribute)];

    private static bool HasAnnotation(MemberInfo member, Type attribute) => member.GetCustomAttributes(attribute, inherit: false).Length > 0;

    [TestMethod]
    [Timeout(60_000)]
    public void TheEfEntryPoints_CarryBothTrimAndAotAnnotations_AndNoOtherMemberOfTheAssemblyDoes()
    {
        // The decision (docs/compatibility-and-versioning.md): IsAotCompatible stays on, the memory and JSONL types keep the claim,
        // and the five EF entry points say that EF Core is not trim or Native AOT safe: the four that need EF Core's model, and the
        // migration helper's create, whose column names EF Core reads by reflection (a Native AOT publish loses them). Its drop needs
        // no reflection. No type may carry the attributes otherwise.
        HashSet<string> expected =
        [
            "EfAuditReader`1..ctor",
            "EfAuditWriter`1..ctor",
            "Web3AuditModelBuilderExtensions.AddWeb3Auditing",
            "Web3AuditDbContextExtensions.StageWeb3Audit",
            "Web3AuditMigrationBuilderExtensions.CreateWeb3AuditTable",
        ];
        List<string> annotated = [];
        foreach (Type type in Shipped.GetTypes())
        {
            Assert.IsFalse(RequiresAttributes.Any(a => HasAnnotation(type, a)), $"{type.FullName}: a type-level annotation would cover members the decision leaves clean");
            foreach (MemberInfo member in type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                bool unreferenced = HasAnnotation(member, typeof(RequiresUnreferencedCodeAttribute));
                bool dynamic = HasAnnotation(member, typeof(RequiresDynamicCodeAttribute));
                if (unreferenced || dynamic)
                {
                    Assert.IsTrue(unreferenced && dynamic, $"{type.Name}.{member.Name} carries only one of the two annotations");
                    annotated.Add($"{type.Name}.{member.Name}");
                }
            }
        }

        CollectionAssert.AreEquivalent(expected.ToArray(), annotated.ToArray());
    }

    [TestMethod]
    [Timeout(60_000)]
    public void NoNonEfPublicTypeIsAnnotated_SoTheMemoryAndJsonlWritersKeepTheAotClaim()
    {
        foreach (Type type in Shipped.GetExportedTypes().Where(t => !InEfNamespace(t)))
        {
            foreach (MemberInfo member in type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                Assert.IsFalse(RequiresAttributes.Any(a => HasAnnotation(member, a)), $"{type.Name}.{member.Name} is annotated, which would warn memory and JSONL consumers");
            }
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheEfWritersAndReadersTypeParameters_DeclareWhatTheContextFactoryRequires()
    {
        // ILC reports IL2091 at the field of type IDbContextFactory<TContext> when TContext lacks these (the Roslyn analyser does not).
        DynamicallyAccessedMemberTypes needed = DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties;
        foreach (Type type in new[] { typeof(EfAuditWriter<>), typeof(EfAuditReader<>) })
        {
            DynamicallyAccessedMembersAttribute attribute = type.GetGenericArguments()[0].GetCustomAttribute<DynamicallyAccessedMembersAttribute>()!;

            Assert.IsNotNull(attribute, type.Name);
            Assert.AreEqual(needed, attribute.MemberTypes & needed, type.Name);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheShippingProject_KeepsIsAotCompatibleOn_WithWarningsAsErrors()
    {
        string root = BuildInputPaths.Root;
        XDocument project = XDocument.Load(Path.Combine(root, "src", "EccentricWare.Web3.Auditing", "EccentricWare.Web3.Auditing.csproj"));
        string?[] aot = [.. project.Descendants().Where(e => e.Name.LocalName == "IsAotCompatible").Select(e => e.Value.Trim())];
        string?[] warnings = [.. XDocument.Load(Path.Combine(root, "Directory.Build.props")).Descendants().Where(e => e.Name.LocalName == "TreatWarningsAsErrors").Select(e => e.Value.Trim())];

        CollectionAssert.AreEqual(new string?[] { "true" }, aot);
        CollectionAssert.AreEqual(new string?[] { "true" }, warnings);
    }
}
