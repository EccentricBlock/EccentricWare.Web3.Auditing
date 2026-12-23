using System.Reflection;

namespace EccentricWare.Web3.Auditing.Tests;

/// <summary>Guards the size and independence of the public surface. The exact member list is held by PublicAPI.Unshipped.txt.</summary>
[TestClass]
public sealed class PublicSurfaceTests
{
    private static readonly string[] ExpectedPublicTypes =
    [
        "AuditComparison",
        "AuditDisposition",
        "AuditExpectationLink",
        "AuditObservedOutcome",
        "AuditReceipt",
        "AuditReceiptReason",
        "AuditReceiptStatus",
        "AuditWriterDurability",
        "IAuditWriter",
        "MemoryAuditWriter",
        "MemoryAuditWriterOptions",
        "MemoryAuditWriterStatistics",
        "Web3AuditEvent",
        "Web3AuditEventKind",
    ];

    [TestMethod]
    public void PublicTypes_AreExactlyTheDocumentedSet()
    {
        string[] actual = typeof(Web3AuditEvent).Assembly.GetExportedTypes().Select(t => t.Name).Order(StringComparer.Ordinal).ToArray();

        CollectionAssert.AreEqual(ExpectedPublicTypes, actual);
    }

    [TestMethod]
    public void TheAssembly_ReferencesOnlyTheBaseClassLibrary()
    {
        string[] references = typeof(Web3AuditEvent).Assembly.GetReferencedAssemblies().Select(a => a.Name ?? string.Empty).ToArray();

        Assert.IsNotEmpty(references);
        foreach (string name in references)
        {
            Assert.IsTrue(name.StartsWith("System.", StringComparison.Ordinal) || name is "netstandard" or "mscorlib", $"unexpected reference {name}");
        }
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
        Assert.AreEqual(typeof(Task<AuditReceipt>), abstractMethods[0].ReturnType);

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
    public void ReceiptStatus_HasTheFourDocumentedValuesInOrder()
    {
        // An enum pin only. That the memory writer never returns COMMITTED is asserted in the writer tests.
        CollectionAssert.AreEqual(
            new[] { AuditReceiptStatus.Unknown, AuditReceiptStatus.Failed, AuditReceiptStatus.Accepted, AuditReceiptStatus.Committed },
            Enum.GetValues<AuditReceiptStatus>());
    }
}
