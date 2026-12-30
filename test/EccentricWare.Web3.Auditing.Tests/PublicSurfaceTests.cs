using System.Reflection;

namespace EccentricWare.Web3.Auditing.Tests;

/// <summary>Guards the size and independence of the public surface. The exact member list is held by PublicAPI.Shipped.txt and PublicAPI.Unshipped.txt.</summary>
[TestClass]
public sealed class PublicSurfaceTests
{
    private static readonly string[] ExpectedPublicTypes =
    [
        "AuditComparison",
        "AuditDisposition",
        "AuditEventPage",
        "AuditExpectationLink",
        "AuditObservedOutcome",
        "AuditReadStatus",
        "AuditReceipt",
        "AuditReceiptReason",
        "AuditReceiptStatus",
        "AuditRow",
        "AuditRowPage",
        "AuditWriterDurability",
        "EfAuditReaderOptions",
        "EfAuditReader`1",
        "EfAuditWriterOptions",
        "EfAuditWriter`1",
        "IAuditWriter",
        "JsonlAuditWriter",
        "JsonlAuditWriterOptions",
        "JsonlAuditWriterStatistics",
        "LogMirrorAuditWriter",
        "LogMirrorAuditWriterOptions",
        "LogMirrorContent",
        "MemoryAuditWriter",
        "MemoryAuditWriterOptions",
        "MemoryAuditWriterStatistics",
        "Web3AuditDbContextExtensions",
        "Web3AuditEvent",
        "Web3AuditEventKind",
        "Web3AuditMigrationBuilderExtensions",
        "Web3AuditModelBuilderExtensions",
        "Web3AuditRecord",
    ];

    // The one place the EF types live. Every public type in this namespace is EF code; no other public type is.
    private const string EfNamespace = "EccentricWare.Web3.Auditing.EntityFrameworkCore";

    private static readonly string[] ExpectedEfPublicTypes =
    [
        "AuditEventPage", "AuditReadStatus", "AuditRow", "AuditRowPage", "EfAuditReaderOptions", "EfAuditReader`1", "EfAuditWriterOptions", "EfAuditWriter`1",
        "Web3AuditDbContextExtensions", "Web3AuditMigrationBuilderExtensions", "Web3AuditModelBuilderExtensions", "Web3AuditRecord",
    ];

    [TestMethod]
    public void PublicTypes_AreExactlyTheDocumentedSet()
    {
        string[] actual = typeof(Web3AuditEvent).Assembly.GetExportedTypes().Select(t => t.Name).Order(StringComparer.Ordinal).ToArray();

        CollectionAssert.AreEqual(ExpectedPublicTypes, actual);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheAssembly_ReferencesOnlyTheBaseClassLibraryAndTheThreeApprovedPackages()
    {
        // The package has three approved runtime packages, and their assemblies are the only references allowed beyond the base class
        // library. The Sqlite provider is not among them. Code uses all three, so the compiler records all three.
        string[] references = typeof(Web3AuditEvent).Assembly.GetReferencedAssemblies().Select(a => a.Name ?? string.Empty).ToArray();
        string[] efCore = ["Microsoft.EntityFrameworkCore", "Microsoft.EntityFrameworkCore.Relational"];
        string[] approved = [.. efCore, "Microsoft.Extensions.Logging.Abstractions"];

        Assert.IsNotEmpty(references);
        foreach (string name in references)
        {
            Assert.IsTrue(name.StartsWith("System.", StringComparison.Ordinal) || name is "netstandard" or "mscorlib" || approved.Contains(name), $"unexpected reference {name}");
        }

        CollectionAssert.IsSubsetOf(approved, references);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheEfTypes_AreExactlyTheDocumentedPublicOnesInTheEfNamespace_AndNoOtherNamespaceHoldsEfCode()
    {
        string[] efPublic = typeof(Web3AuditEvent).Assembly.GetExportedTypes().Where(t => t.Namespace == EfNamespace).Select(t => t.Name).Order(StringComparer.Ordinal).ToArray();
        string[] others = typeof(Web3AuditEvent).Assembly.GetExportedTypes().Where(t => t.Namespace != EfNamespace).Select(t => t.Namespace ?? string.Empty).Distinct().ToArray();

        CollectionAssert.AreEqual(ExpectedEfPublicTypes, efPublic);
        CollectionAssert.AreEqual(new[] { "EccentricWare.Web3.Auditing" }, others);
    }

    [TestMethod]
    public void EfAuditWriter_IsASealedAuditWriter_WithOnePublicConstructor_AndNoDisposal()
    {
        Type writer = typeof(EntityFrameworkCore.EfAuditWriter<>);

        Assert.IsTrue(writer.IsSealed);
        Assert.IsTrue(typeof(IAuditWriter).IsAssignableFrom(typeof(EntityFrameworkCore.EfAuditWriter<AuditTestContext>)));
        Assert.IsFalse(typeof(IDisposable).IsAssignableFrom(writer), "the writer owns no unmanaged resource and no thread");
        ConstructorInfo only = Assert.ContainsSingle(writer.GetConstructors());
        CollectionAssert.AreEqual(new[] { "contextFactory", "options" }, only.GetParameters().Select(p => p.Name).ToArray());
        string[] publicMethods = [.. writer.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(m => m.Name).Order(StringComparer.Ordinal)];
        CollectionAssert.AreEqual(
            new[] { "WriteAsync", "get_Durability", "get_WriterId" },
            publicMethods,
            "no public member beyond the interface and the two descriptive properties: no statistics type in this increment");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void EfAuditReader_IsSealed_WithOnePublicConstructor_SixQueries_AndNoDisposal()
    {
        Type reader = typeof(EntityFrameworkCore.EfAuditReader<>);

        Assert.IsTrue(reader.IsSealed);
        Assert.IsFalse(typeof(IDisposable).IsAssignableFrom(reader), "the reader owns no unmanaged resource and no thread");
        ConstructorInfo only = Assert.ContainsSingle(reader.GetConstructors());
        CollectionAssert.AreEqual(new[] { "contextFactory", "options" }, only.GetParameters().Select(p => p.Name).ToArray());
        MethodInfo[] queries = [.. reader.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(m => !m.IsSpecialName)];
        AssertOneReadOnlyCounter(reader, "IntegrityViolations");
        CollectionAssert.AreEqual(
            new[] { "ReadEventAsync", "ReadEventsByOperationAsync", "ReadEventsByTimeAsync", "ReadRowAsync", "ReadRowsByOperationAsync", "ReadRowsByTimeAsync" },
            queries.Select(m => m.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.IsTrue(queries.All(m => m.GetParameters()[^1].ParameterType == typeof(CancellationToken)), "every call takes a token");

        // The paging arguments come first among the optional ones in every paged query, so a bare number is never taken for an ordinal.
        foreach (MethodInfo query in queries.Where(m => m.GetParameters().Any(p => p.Name == "pageSize")))
        {
            string[] optional = [.. query.GetParameters().Where(p => p.IsOptional).Select(p => p.Name!)];
            CollectionAssert.AreEqual(new[] { "pageSize", "cursor" }, optional.Take(2).ToArray(), query.Name);
        }
        Assert.IsTrue(queries.All(m => !m.ReturnType.GetGenericArguments().Contains(typeof(AuditReceipt))), "a read returns no receipt");

        Type options = typeof(EntityFrameworkCore.EfAuditReaderOptions);
        PropertyInfo[] properties = options.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        Assert.IsTrue(options.IsSealed);
        Assert.HasCount(4, properties);
        Assert.IsTrue(properties.All(p => p.SetMethod!.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(System.Runtime.CompilerServices.IsExternalInit))), "init-only");
    }

    private static void AssertOneReadOnlyCounter(Type type, string name)
    {
        PropertyInfo only = Assert.ContainsSingle(type.GetProperties(BindingFlags.Public | BindingFlags.Instance));
        Assert.AreEqual((name, typeof(long)), (only.Name, only.PropertyType));
        Assert.IsNull(only.SetMethod, "read-only");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ReadStatus_HasTheDocumentedValues_WithFixedNumbers_AndAnUnsetOneIsNotSuccess()
    {
        CollectionAssert.AreEqual(
            new[]
            {
                ("Unspecified", 0), ("Success", 1), ("Saturated", 2), ("Timeout", 3), ("Cancelled", 4), ("InvalidCursor", 5), ("CorruptRecord", 6),
                ("UnsupportedSchemaVersion", 7), ("IntegrityViolation", 8), ("StorageUnavailable", 9),
            },
            Enum.GetValues<EntityFrameworkCore.AuditReadStatus>().Select(v => (v.ToString(), (int)v)).ToArray());
    }

    [TestMethod]
    public void EfAuditWriterOptions_AreInitOnly_AndSealed()
    {
        Type options = typeof(EntityFrameworkCore.EfAuditWriterOptions);
        PropertyInfo[] properties = options.GetProperties(BindingFlags.Public | BindingFlags.Instance);

        Assert.IsTrue(options.IsSealed);
        Assert.HasCount(9, properties);
        foreach (PropertyInfo property in properties)
        {
            Assert.IsTrue(property.SetMethod!.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(System.Runtime.CompilerServices.IsExternalInit)), $"{property.Name} must be init-only");
        }
    }

    [TestMethod]
    public void Web3AuditRecord_IsASealedEntity_WithInitOnlyProperties_AndTheExtensionClassesAreStatic()
    {
        Type record = typeof(EntityFrameworkCore.Web3AuditRecord);

        Assert.IsTrue(record.IsSealed);
        Assert.HasCount(15, record.GetProperties(BindingFlags.Public | BindingFlags.Instance));
        foreach (PropertyInfo property in record.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            Assert.IsTrue(property.SetMethod!.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(System.Runtime.CompilerServices.IsExternalInit)), $"{property.Name} must be init-only");
        }

        foreach (Type extensions in new[] { typeof(EntityFrameworkCore.Web3AuditModelBuilderExtensions), typeof(EntityFrameworkCore.Web3AuditDbContextExtensions) })
        {
            Assert.IsTrue(extensions.IsAbstract && extensions.IsSealed, extensions.Name + " is static");
            MethodInfo method = Assert.ContainsSingle(extensions.GetMethods(BindingFlags.Public | BindingFlags.Static));
            Assert.IsTrue(method.IsDefined(typeof(System.Runtime.CompilerServices.ExtensionAttribute), inherit: false), method.Name);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void LogMirrorAuditWriter_IsASealedAuditWriter_WithOnePublicConstructor_AndNoDisposal()
    {
        Type writer = typeof(LogMirrorAuditWriter);

        Assert.IsTrue(writer.IsSealed);
        Assert.IsTrue(typeof(IAuditWriter).IsAssignableFrom(writer));
        Assert.IsFalse(typeof(IDisposable).IsAssignableFrom(writer), "the host owns the logger factory, and the writer owns nothing else");
        ConstructorInfo only = Assert.ContainsSingle(writer.GetConstructors());
        CollectionAssert.AreEqual(new[] { "options" }, only.GetParameters().Select(p => p.Name).ToArray());
        CollectionAssert.AreEqual(
            new[] { "WriteAsync", "get_Durability", "get_LoggingFailures", "get_WriterId" },
            writer.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(m => m.Name).Order(StringComparer.Ordinal).ToArray(),
            "no public member beyond the interface, the two descriptive properties and the count of logging failures");
        PropertyInfo failures = writer.GetProperty("LoggingFailures")!;
        Assert.AreEqual(typeof(long), failures.PropertyType);
        Assert.IsNull(failures.SetMethod, "read-only");

        Type options = typeof(LogMirrorAuditWriterOptions);
        PropertyInfo[] properties = options.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        Assert.IsTrue(options.IsSealed);
        Assert.HasCount(3, properties);
        Assert.IsTrue(properties.All(p => p.SetMethod!.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(System.Runtime.CompilerServices.IsExternalInit))), "init-only");
        CollectionAssert.AreEqual(
            new[] { ("Outcome", 0), ("Keys", 1), ("Full", 2) },
            Enum.GetValues<LogMirrorContent>().Select(v => (v.ToString(), (int)v)).ToArray(),
            "the default of the enum is the level that copies no identity");
    }

    [TestMethod]
    public void MemoryAuditWriter_IsAnAuditWriter()
    {
        Assert.IsTrue(typeof(IAuditWriter).IsAssignableFrom(typeof(MemoryAuditWriter)));
    }

    [TestMethod]
    public void TheInterface_HasOneRequiredMethod_AndTwoDefaultMembers()
    {
        // Pinned deliberately (roadmap R-1, docs/agents/roadmap.md): one abstract method, so a writer written against the
        // one-method interface keeps compiling and running, plus the two default interface members that describe a writer.
        // Making either property abstract, or adding any abstract member, is a breaking change for every implementer.
        Type writer = typeof(IAuditWriter);

        Assert.HasCount(5, writer.GetMembers(), "WriteAsync, the two properties and their two getters");
        MethodInfo[] abstractMethods = [.. writer.GetMethods().Where(m => m.IsAbstract)];
        Assert.HasCount(1, abstractMethods);
        Assert.AreEqual(nameof(IAuditWriter.WriteAsync), abstractMethods[0].Name);
        Assert.AreEqual(typeof(ValueTask<AuditReceipt>), abstractMethods[0].ReturnType);

        PropertyInfo id = writer.GetProperty(nameof(IAuditWriter.WriterId))!;
        PropertyInfo durability = writer.GetProperty(nameof(IAuditWriter.Durability))!;
        Assert.AreEqual(typeof(string), id.PropertyType);
        Assert.AreEqual(typeof(AuditWriterDurability), durability.PropertyType);
        Assert.IsFalse(id.GetMethod!.IsAbstract, "WriterId must stay a default interface member");
        Assert.IsFalse(durability.GetMethod!.IsAbstract, "Durability must stay a default interface member");
        Assert.IsNull(id.SetMethod);
        Assert.IsNull(durability.SetMethod);
        Assert.AreEqual(NullabilityState.Nullable, new NullabilityInfoContext().Create(id).ReadState, "WriterId is string?");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void EveryWritersWriteAsync_ReturnsAValueTaskOfTheReceipt()
    {
        Type[] writers = [.. typeof(IAuditWriter).Assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IAuditWriter).IsAssignableFrom(t))];

        Assert.IsNotEmpty(writers);
        foreach (Type writer in writers)
        {
            MethodInfo write = writer.GetMethod(nameof(IAuditWriter.WriteAsync))!;
            Assert.AreEqual(typeof(ValueTask<AuditReceipt>), write.ReturnType, writer.Name);
        }
    }

    [TestMethod]
    public void WriterDurability_HasTheFourDocumentedValues_WithFixedNumbers()
    {
        // The numbers are part of the contract: a durable writer, a host and any stored value rely on them.
        CollectionAssert.AreEqual(
            new[] { ("Unspecified", 0), ("Volatile", 1), ("BestEffortPersistent", 2), ("Durable", 3) },
            Enum.GetValues<AuditWriterDurability>().Select(v => (v.ToString(), (int)v)).ToArray());
        Assert.AreEqual(AuditWriterDurability.Unspecified, default, "an unset level must never read as durable");
    }

    [TestMethod]
    public void ReceiptReason_HasTheDocumentedValues_WithFixedNumbers()
    {
        CollectionAssert.AreEqual(
            new[]
            {
                ("None", 0), ("Retained", 1), ("DuplicateRetry", 2), ("Cancelled", 3), ("Conflict", 4), ("EventTooLarge", 5),
                ("Saturated", 6), ("StorageUnavailable", 7),
            },
            Enum.GetValues<AuditReceiptReason>().Select(v => (v.ToString(), (int)v)).ToArray());
    }

    [TestMethod]
    public void MemoryAuditWriter_HasNoBackgroundWorkOrDisposal()
    {
        Assert.IsFalse(typeof(IDisposable).IsAssignableFrom(typeof(MemoryAuditWriter)));
        Assert.IsFalse(typeof(IAsyncDisposable).IsAssignableFrom(typeof(MemoryAuditWriter)));
        Assert.IsTrue(typeof(MemoryAuditWriter).IsSealed);
    }

    [TestMethod]
    public void JsonlAuditWriter_IsASealedDisposableAuditWriter_WithOnePublicConstructor_AndItsTestSeamsAreInternal()
    {
        Type writer = typeof(JsonlAuditWriter);

        Assert.IsTrue(writer.IsSealed);
        Assert.IsTrue(typeof(IAuditWriter).IsAssignableFrom(writer));
        Assert.IsTrue(typeof(IDisposable).IsAssignableFrom(writer));
        Assert.IsFalse(typeof(IAsyncDisposable).IsAssignableFrom(writer), "disposal is synchronous: the writer has no background work to await");
        ConstructorInfo only = Assert.ContainsSingle(writer.GetConstructors());
        Assert.AreEqual(typeof(JsonlAuditWriterOptions), Assert.ContainsSingle(only.GetParameters()).ParameterType, "the clock and the file seams are not public");
        string[] publicMethods = [.. writer.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(m => m.Name).Order(StringComparer.Ordinal)];
        CollectionAssert.AreEqual(
            new[] { "Dispose", "GetStatistics", "WriteAsync", "get_Durability", "get_WriterId" },
            publicMethods,
            "no public member beyond the interface, disposal, statistics and the two descriptive properties");
    }

    [TestMethod]
    public void JsonlAuditWriterOptions_AreInitOnly_AndRequireADirectory()
    {
        Type options = typeof(JsonlAuditWriterOptions);
        PropertyInfo[] properties = options.GetProperties(BindingFlags.Public | BindingFlags.Instance);

        Assert.IsNotEmpty(properties);
        foreach (PropertyInfo property in properties)
        {
            MethodInfo setter = property.SetMethod!;
            Assert.IsTrue(setter.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(System.Runtime.CompilerServices.IsExternalInit)), $"{property.Name} must be init-only");
        }

        Assert.HasCount(1, options.GetProperty(nameof(JsonlAuditWriterOptions.DirectoryPath))!.GetCustomAttributes(typeof(System.Runtime.CompilerServices.RequiredMemberAttribute), inherit: false), "DirectoryPath is required");
        Assert.IsTrue(options.IsSealed);
    }

    [TestMethod]
    public void JsonlAuditWriterStatistics_IsAReadOnlySnapshot_WithNoPublicConstructor()
    {
        Type statistics = typeof(JsonlAuditWriterStatistics);

        Assert.IsTrue(statistics.IsSealed);
        Assert.IsEmpty(statistics.GetConstructors(), "only the writer creates a snapshot");
        Assert.IsTrue(statistics.GetProperties().All(p => p.SetMethod is null), "every statistic is read-only");
    }

    [TestMethod]
    public void JsonlAuditWriter_HasNoTimerThreadTaskOrQueueOfPendingWrites()
    {
        // jsonl-admission-before-work: a write is synchronous under one lock, so the writer holds no timer, thread, task or channel,
        // and its only queue holds the recent keys (events), never pending writes.
        FieldInfo[] fields = typeof(JsonlAuditWriter).GetFields(BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public);

        Assert.IsNotEmpty(fields);
        foreach (FieldInfo field in fields)
        {
            Type type = field.FieldType;
            Assert.IsFalse(typeof(Task).IsAssignableFrom(type) || typeof(Thread).IsAssignableFrom(type) || typeof(System.Threading.Timer).IsAssignableFrom(type) || typeof(TimerCallback).IsAssignableFrom(type), $"{field.Name}: {type}");
            Assert.IsFalse(type.IsGenericType && type.GetGenericArguments().Any(a => typeof(Task).IsAssignableFrom(a) || a == typeof(TaskCompletionSource<AuditReceipt>)), $"{field.Name}: {type} would hold pending work");
            Assert.IsFalse(type.Namespace == "System.Threading.Channels" || type.Name.StartsWith("BlockingCollection", StringComparison.Ordinal), $"{field.Name}: {type}");
        }

        Assert.HasCount(1, fields.Where(f => f.FieldType == typeof(Queue<Web3AuditEvent>)).ToArray(), "the one queue is the recent-key window");
    }

    [TestMethod]
    public void ReceiptStatus_HasTheFourDocumentedValuesInOrder()
    {
        // An enum pin only. That the memory writer never returns COMMITTED is asserted in the writer tests.
        CollectionAssert.AreEqual(
            new[] { AuditReceiptStatus.Unknown, AuditReceiptStatus.Failed, AuditReceiptStatus.Accepted, AuditReceiptStatus.Committed },
            Enum.GetValues<AuditReceiptStatus>());
    }
}
