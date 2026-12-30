using System.Reflection;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace EccentricWare.Web3.Auditing.Tests.Writer;

/// <summary>
/// The writer capability members (<c>WriterId</c> and <c>Durability</c>, default interface members) and the invariant
/// <c>only-durable-writers-commit</c>: a writer whose durability is not <c>Durable</c> never returns COMMITTED.
/// Every check goes through an <see cref="IAuditWriter"/> reference, because that is the only place a default member exists.
/// </summary>
[TestClass]
public sealed class WriterCapabilityTests
{
    // An implementer written against the one-method interface, implicit and explicit. Neither mentions the new members.
    private sealed class OneMethodWriter : IAuditWriter
    {
        public ValueTask<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.None, "one-method", entry));
    }

    private sealed class ExplicitOneMethodWriter : IAuditWriter
    {
        ValueTask<AuditReceipt> IAuditWriter.WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.None, "explicit-one-method", entry));
    }

    // Same names, wrong types: the interface members are NOT implemented, so the defaults stay in force (roadmap R-1 caveat).
    private sealed class SameNamesOfOtherTypesWriter(int id, int level) : IAuditWriter
    {
        public int WriterId => id;

        public int Durability => level;

        public ValueTask<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.None, "other-types", entry));
    }

    // Same names and types, declared on the class: implicitly implements the interface members once compiled against them.
    private sealed class ImplicitMembersWriter : IAuditWriter
    {
        public string? WriterId => "implicit-writer";

        public AuditWriterDurability Durability => AuditWriterDurability.BestEffortPersistent;

        public ValueTask<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new AuditReceipt(AuditReceiptStatus.Accepted, AuditReceiptReason.Retained, "implicit-writer", entry));
    }

    // Explicit implementation of a default member has to name the interface.
    private sealed class ExplicitMembersWriter : IAuditWriter
    {
        string? IAuditWriter.WriterId => "explicit-writer";

        AuditWriterDurability IAuditWriter.Durability => AuditWriterDurability.Durable;

        public ValueTask<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new AuditReceipt(AuditReceiptStatus.Committed, AuditReceiptReason.Retained, "explicit-writer", entry));
    }

    // A writer that reports a non-durable level and returns COMMITTED anyway: the invariant test must catch it.
    private sealed class LyingVolatileWriter : IAuditWriter
    {
        public string? WriterId => "liar";

        public AuditWriterDurability Durability => AuditWriterDurability.Volatile;

        public ValueTask<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new AuditReceipt(
                cancellationToken.IsCancellationRequested ? AuditReceiptStatus.Failed : AuditReceiptStatus.Committed,
                cancellationToken.IsCancellationRequested ? AuditReceiptReason.Cancelled : AuditReceiptReason.Retained,
                "liar",
                entry));
    }

    // A writer that is not in the registry.
    private sealed class UnlistedWriter : IAuditWriter
    {
        public ValueTask<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.None, "unlisted", entry));
    }

    [TestMethod]
    public void AnOldStyleOneMethodImplementer_ReportsUnspecifiedAndANullIdentity_ThroughTheInterface()
    {
        foreach (IAuditWriter writer in new IAuditWriter[] { new OneMethodWriter(), new ExplicitOneMethodWriter() })
        {
            Assert.IsNull(writer.WriterId, writer.GetType().Name);
            Assert.AreEqual(AuditWriterDurability.Unspecified, writer.Durability, writer.GetType().Name);
        }
    }

    [TestMethod]
    public void TheDefaultMembers_AreReachableOnlyThroughTheInterface_NotThroughAnImplementerThatDoesNotDeclareThem()
    {
        Assert.IsNull(typeof(OneMethodWriter).GetProperty("WriterId"));
        Assert.IsNull(typeof(OneMethodWriter).GetProperty("Durability"));
        Assert.IsNotNull(typeof(IAuditWriter).GetProperty(nameof(IAuditWriter.WriterId)));
        Assert.IsNotNull(typeof(IAuditWriter).GetProperty(nameof(IAuditWriter.Durability)));
    }

    [TestMethod]
    public void AnImplementerWithSameNamedMembersOfOtherTypes_SilentlyFallsBackToTheDefaults()
    {
        // The roadmap caveat: the class compiles, but its int members do not implement the interface's members.
        IAuditWriter writer = new SameNamesOfOtherTypesWriter(7, 3);

        Assert.IsNull(writer.WriterId);
        Assert.AreEqual(AuditWriterDurability.Unspecified, writer.Durability);
        Assert.AreEqual(3, ((SameNamesOfOtherTypesWriter)writer).Durability, "the class's own member is untouched");
    }

    [TestMethod]
    public void AnImplementerThatDeclaresTheMembersWithMatchingTypes_OverridesTheDefaults_ImplicitlyOrExplicitly()
    {
        IAuditWriter implicitWriter = new ImplicitMembersWriter();
        IAuditWriter explicitWriter = new ExplicitMembersWriter();

        Assert.AreEqual("implicit-writer", implicitWriter.WriterId);
        Assert.AreEqual(AuditWriterDurability.BestEffortPersistent, implicitWriter.Durability);
        Assert.AreEqual("explicit-writer", explicitWriter.WriterId);
        Assert.AreEqual(AuditWriterDurability.Durable, explicitWriter.Durability);
    }

    [TestMethod]
    public void MemoryAuditWriter_ReportsItsWriterIdAndVolatile_ThroughTheInterface()
    {
        MemoryAuditWriter configured = TestEvents.Writer(writerId: "memory:cap-test");
        MemoryAuditWriter generated = new();

        IAuditWriter viaConfigured = ViaInterface.Of(configured);
        IAuditWriter viaGenerated = ViaInterface.Of(generated);

        Assert.AreEqual("memory:cap-test", viaConfigured.WriterId);
        Assert.AreEqual(AuditWriterDurability.Volatile, viaConfigured.Durability);
        Assert.AreEqual(generated.WriterId, viaGenerated.WriterId);
        Assert.StartsWith("memory:", viaGenerated.WriterId);
        Assert.AreEqual(AuditWriterDurability.Volatile, viaGenerated.Durability);

        // The class members and the interface members agree.
        Assert.AreEqual(AuditWriterDurability.Volatile, configured.Durability);
        Assert.AreEqual(configured.WriterId, viaConfigured.WriterId);
    }

    [TestMethod]
    public void MemoryAuditWriter_ImplementsTheMembersItself_NotTheInterfaceDefaults()
    {
        // The R-1 caveat: an existing same-named member is only picked up when recompiled against the interface, and only with
        // exactly matching types. Prove the map points at MemoryAuditWriter's own members, so a type change cannot silently
        // fall back to the defaults while a test that merely compares values still passes.
        InterfaceMapping map = typeof(MemoryAuditWriter).GetInterfaceMap(typeof(IAuditWriter));

        foreach (string accessor in new[] { "get_WriterId", "get_Durability" })
        {
            int index = Array.FindIndex(map.InterfaceMethods, m => m.Name == accessor);
            Assert.IsGreaterThanOrEqualTo(0, index, accessor);
            Assert.AreEqual(typeof(MemoryAuditWriter), map.TargetMethods[index].DeclaringType, $"{accessor} must be implemented by MemoryAuditWriter");
        }
    }

    [TestMethod]
    public async Task AReceiptFromTheMemoryWriter_CarriesTheIdentityTheWriterReports()
    {
        IAuditWriter writer = ViaInterface.Of(TestEvents.Writer(writerId: "memory:cap-test"));
        Web3AuditEvent entry = TestEvents.Decision("evt-1");

        AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);

        Assert.AreEqual(writer.WriterId, receipt.WriterId);
        Assert.IsTrue(receipt.IsBoundTo(writer.WriterId!, entry));
    }

    [TestMethod]
    public void EveryConcreteWriterInTheAssembly_HasAnEntryInTheRegistry()
    {
        IReadOnlyList<Type> missing = AuditWriterRegistry.Unregistered(AuditWriterRegistry.ShippedImplementers());

        Assert.IsEmpty(
            missing,
            "These IAuditWriter implementers have no entry in AuditWriterRegistry.All (test/EccentricWare.Web3.Auditing.Tests/TestSupport/AuditWriterRegistry.cs), so the capability and only-durable-writers-commit tests do not cover them. Add one entry each: "
            + string.Join(", ", missing.Select(t => t.FullName)));
    }

    [TestMethod]
    public void TheRegistry_HasNoStaleEntries_AndNoDuplicates()
    {
        HashSet<Type> shipped = [.. AuditWriterRegistry.ShippedImplementers().Select(AuditWriterRegistry.Key)];

        foreach (WriterUnderTest entry in AuditWriterRegistry.All)
        {
            Assert.Contains(entry.ImplementerType, shipped, $"{entry.Name}: {entry.ImplementerType} is not a concrete IAuditWriter in the shipping assembly");
        }

        Assert.HasCount(AuditWriterRegistry.All.Count, AuditWriterRegistry.All.Select(e => e.ImplementerType).Distinct().ToArray());
        Assert.HasCount(AuditWriterRegistry.All.Count, AuditWriterRegistry.All.Select(e => e.Name).Distinct().ToArray());
    }

    [TestMethod]
    public void AnImplementerMissingFromTheRegistry_IsReported()
    {
        // Proves the reflection check can fail: a type that is not in the table is named.
        IReadOnlyList<Type> missing = AuditWriterRegistry.Unregistered([typeof(MemoryAuditWriter), typeof(UnlistedWriter)]);

        CollectionAssert.AreEqual(new[] { typeof(UnlistedWriter) }, missing.ToArray());
    }

    [TestMethod]
    public void EveryRegisteredWriter_ReportsANonNullWriterIdAndADurabilityOtherThanUnspecified_ThroughTheInterface()
    {
        Assert.IsNotEmpty(AuditWriterRegistry.All);
        foreach (WriterUnderTest entry in AuditWriterRegistry.All)
        {
            using WriterFixture fixture = entry.Create();
            IAuditWriter writer = fixture.Writer;

            Assert.AreEqual(entry.ImplementerType, AuditWriterRegistry.Key(writer.GetType()), $"{entry.Name}: the factory built another type");
            Assert.IsNotNull(writer.WriterId, $"{entry.Name}: WriterId is null, so a host cannot check it (old-style default?)");
            Assert.AreNotEqual(AuditWriterDurability.Unspecified, writer.Durability, $"{entry.Name}: Durability is Unspecified. Override IAuditWriter.Durability with a type-exact member.");
            Assert.AreEqual(entry.ExpectedDurability, writer.Durability, $"{entry.Name}: the registry pins the level the writer must report");

            // The identity must be one the receipt constructor accepts, because it is stamped on every receipt.
            _ = new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.None, writer.WriterId, TestEvents.Decision("evt-1"));
        }
    }

    [TestMethod]
    public async Task OnlyDurableWritersCommit_NoRegisteredWriterThatIsNotDurable_EverReturnsCommitted()
    {
        int checkedWriters = 0;
        foreach (WriterUnderTest entry in AuditWriterRegistry.All)
        {
            using WriterFixture fixture = entry.Create();
            if (fixture.Writer.Durability == AuditWriterDurability.Durable)
            {
                continue; // a Durable writer may commit; its own tests prove it does so only when durability is established
            }

            await OutcomeBattery.AssertNeverCommittedAsync(fixture.Writer);
            checkedWriters++;
        }

        Assert.IsGreaterThanOrEqualTo(1, checkedWriters, "the memory writer is registered and is not durable");
    }

    [TestMethod]
    public async Task TheBattery_ReachesEveryOutcomeTheMemoryWriterCanProduce_AndNeverTheTwoNewReasons()
    {
        WriterUnderTest memory = AuditWriterRegistry.All.Single(e => e.ImplementerType == typeof(MemoryAuditWriter));
        using WriterFixture fixture = memory.Create();

        IReadOnlyList<BatteryStep> steps = await OutcomeBattery.RunAsync(fixture.Writer);

        CollectionAssert.AreEqual(
            new[]
            {
                AuditReceiptReason.Retained, AuditReceiptReason.DuplicateRetry, AuditReceiptReason.DuplicateRetry, AuditReceiptReason.Conflict,
                AuditReceiptReason.Retained, AuditReceiptReason.Retained, AuditReceiptReason.Retained, AuditReceiptReason.Cancelled,
                AuditReceiptReason.Cancelled, AuditReceiptReason.EventTooLarge,
            },
            steps.Select(s => s.Receipt.Reason).ToArray());
        Assert.IsFalse(steps.Any(s => s.Receipt.Reason is AuditReceiptReason.Saturated or AuditReceiptReason.StorageUnavailable), "the memory writer has no admission limit and no storage");
    }

    [TestMethod]
    public async Task TheInvariantTest_CatchesAWriterThatReportsANonDurableLevelAndReturnsCommitted()
    {
        // A mutation check kept as a test: if the battery could not fail, the invariant test would prove nothing.
        await Assert.ThrowsExactlyAsync<AssertFailedException>(() => OutcomeBattery.AssertNeverCommittedAsync(new LyingVolatileWriter()));
    }

    [TestMethod]
    public async Task TheBattery_CatchesAWriterThatReturnsAReceiptForAnotherEvent()
    {
        AssertFailedException failure = await Assert.ThrowsExactlyAsync<AssertFailedException>(() => OutcomeBattery.AssertNeverCommittedAsync(new StoredEventReceiptWriter()));

        StringAssert.Contains(failure.Message, "conflicting content for the same key");
        StringAssert.Contains(failure.Message, "the receipt is for the event that was written");
    }

    [TestMethod]
    public async Task AnOldStyleWriterThatReturnsCommitted_ViolatesTheInvariant_BecauseItReportsUnspecified()
    {
        // A one-method writer reports Unspecified. If it claims COMMITTED it breaks only-durable-writers-commit: it must override
        // Durability with Durable (and a host will reject it for a durable route until it does).
        await Assert.ThrowsExactlyAsync<AssertFailedException>(() => OutcomeBattery.AssertNeverCommittedAsync(new SyntheticCommittingOldStyleWriter()));
    }

    // A writer identity follows the identifier rule, which refuses the four Hangul fillers: letters that look blank.
    [TestMethod]
    [DataRow(0x115F)]
    [DataRow(0x1160)]
    [DataRow(0x3164)]
    [DataRow(0xFFA0)]
    public void AWriterIdHoldingAHangulFiller_IsRefusedByEveryWriterAndReceipt_WithoutEchoingIt(int codePoint)
    {
        string filler = char.ConvertFromUtf32(codePoint);
        string id = "zq7x" + filler;
        using TempDirectory directory = new();
        TestContextFactory unused = new(_ => throw new InvalidOperationException("not used"));
        Web3AuditEvent entry = TestEvents.Numbered(1);
        (string ParamName, Action Make)[] uses =
        [
            ("WriterId", () => _ = new MemoryAuditWriter(new MemoryAuditWriterOptions { WriterId = id })),
            ("WriterId", () => new JsonlAuditWriter(new JsonlAuditWriterOptions { DirectoryPath = directory.Path, WriterId = id }).Dispose()),
            ("WriterId", () => _ = new LogMirrorAuditWriter(new LogMirrorAuditWriterOptions { LoggerFactory = NullLoggerFactory.Instance, WriterId = id })),
            ("WriterId", () => _ = new EfAuditWriter<AuditTestContext>(unused, new EfAuditWriterOptions { WriterId = id })),
            ("writerId", () => _ = new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.None, id, entry)),
        ];

        foreach ((string paramName, Action make) in uses)
        {
            ArgumentException refused = Assert.ThrowsExactly<ArgumentException>(make);
            Assert.AreEqual(paramName, refused.ParamName);
            Assert.IsFalse(refused.Message.Contains(filler, StringComparison.Ordinal) || refused.Message.Contains("zq", StringComparison.Ordinal), refused.Message);
        }
    }

    // A plausible mistake: the receipt is built from the event stored under the key, not from the event just written.
    private sealed class StoredEventReceiptWriter : IAuditWriter
    {
        private readonly Dictionary<string, Web3AuditEvent> _stored = [];

        public string? WriterId => "stored-event";

        public AuditWriterDurability Durability => AuditWriterDurability.Volatile;

        public ValueTask<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken)
        {
            _stored.TryAdd(entry.EventId, entry);
            return ValueTask.FromResult(new AuditReceipt(AuditReceiptStatus.Accepted, AuditReceiptReason.Retained, "stored-event", _stored[entry.EventId]));
        }
    }

    private sealed class SyntheticCommittingOldStyleWriter : IAuditWriter
    {
        public ValueTask<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new AuditReceipt(AuditReceiptStatus.Committed, AuditReceiptReason.Retained, "old-style", entry));
    }
}
