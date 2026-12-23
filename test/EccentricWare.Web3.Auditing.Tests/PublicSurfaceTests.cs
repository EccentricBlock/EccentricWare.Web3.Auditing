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
    public void MemoryAuditWriter_IsAnAuditWriter_AndTheInterfaceHasOneMember()
    {
        Assert.IsTrue(typeof(IAuditWriter).IsAssignableFrom(typeof(MemoryAuditWriter)));
        Assert.HasCount(
            1,
            typeof(IAuditWriter).GetMembers(),
            "IAuditWriter is pinned to one method. Adding a writer identity and a durability level as default interface members is planned work: see roadmap item R-1 in docs/agents/roadmap.md. Update this pin together with that entry (and the PublicAPI lines, the docs and the decision log), not on its own.");
        Assert.AreEqual(typeof(Task<AuditReceipt>), typeof(IAuditWriter).GetMethod(nameof(IAuditWriter.WriteAsync))!.ReturnType);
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
