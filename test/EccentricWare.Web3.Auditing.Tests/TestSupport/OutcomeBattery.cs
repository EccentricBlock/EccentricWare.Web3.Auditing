namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>One step of the battery: what was written and the receipt the writer returned.</summary>
internal sealed record BatteryStep(string Name, Web3AuditEvent Event, AuditReceipt Receipt);

/// <summary>
/// A reusable run of every outcome a writer can reach from the outside: a new event, an identical retry (the same object and an
/// equal rebuilt event), a conflict, a few more events (which evict from a bounded writer), a pre-cancelled token, a retry of a
/// retained event with a pre-cancelled token and an event over the per-event limit. It is the body of the
/// <c>only-durable-writers-commit</c> test: every writer registered in <see cref="AuditWriterRegistry"/> that is not
/// <see cref="AuditWriterDurability.Durable"/> is run through it and must never return COMMITTED.
/// </summary>
/// <remarks>
/// A writer under test must be configured so that <see cref="OversizedEvent"/> is over its per-event limit: use
/// <see cref="RecommendedMaxEventBytes"/>. A writer that cannot be asked about an outcome it does not have (for example a
/// writer with no size limit) simply does not reach it. Extend the battery here when a new way to reach a receipt appears, and
/// every registered writer picks it up.
/// </remarks>
internal static class OutcomeBattery
{
    /// <summary>The per-event limit, in canonical encoded bytes, that makes <see cref="OversizedEvent"/> too large.</summary>
    public const int RecommendedMaxEventBytes = 600;

    /// <summary>A valid decision of about 600 bytes or more, over <see cref="RecommendedMaxEventBytes"/>.</summary>
    public static Web3AuditEvent OversizedEvent() =>
        (EventSpec.Decision() with { EventId = "evt-battery-big", EvidenceReferences = TestEvents.LongRefs(8) }).Build();

    public static async Task<IReadOnlyList<BatteryStep>> RunAsync(IAuditWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        List<BatteryStep> steps = [];

        async Task Step(string name, Web3AuditEvent entry, CancellationToken token = default) =>
            steps.Add(new BatteryStep(name, entry, await writer.WriteAsync(entry, token)));

        Web3AuditEvent first = TestEvents.Numbered(1);
        Web3AuditEvent conflicting = (EventSpec.Decision() with { EventId = first.EventId, FindingCodes = ["X"] }).Build();

        await Step("new event", first);
        await Step("same object again", first);
        await Step("equal rebuilt event", TestEvents.Numbered(1));
        await Step("conflicting content for the same key", conflicting);
        await Step("second new event", TestEvents.Numbered(2));
        await Step("third new event", TestEvents.Numbered(3));
        await Step("fourth new event", TestEvents.Numbered(4));
        await Step("pre-cancelled token, new event", TestEvents.Numbered(5), new CancellationToken(true));
        await Step("pre-cancelled token, retained event", first, new CancellationToken(true));
        await Step("event over the per-event limit", OversizedEvent());
        return steps;
    }

    /// <summary>
    /// Runs the battery and asserts the <c>only-durable-writers-commit</c> invariant for a writer that is not
    /// <see cref="AuditWriterDurability.Durable"/>: no receipt is COMMITTED (so none passes <c>IsCommittedFor</c>), every receipt
    /// carries the writer's own reported identity and is bound to the event that was written, and the battery was not vacuous (the
    /// writer accepted something).
    /// </summary>
    public static async Task AssertNeverCommittedAsync(IAuditWriter writer)
    {
        IReadOnlyList<BatteryStep> steps = await RunAsync(writer);

        foreach (BatteryStep step in steps)
        {
            string what = $"{writer.GetType().Name} ({writer.Durability}) / {step.Name}: {step.Receipt.Status}/{step.Receipt.Reason}";
            Assert.AreNotEqual(AuditReceiptStatus.Committed, step.Receipt.Status, what);
            Assert.AreEqual(writer.WriterId, step.Receipt.WriterId, what + ": the receipt carries the identity the writer reports");
            Assert.IsTrue(step.Receipt.IsBoundTo(writer.WriterId!, step.Event), what + ": the receipt is for the event that was written");

            // The pair must be one the public constructor accepts, so no writer issues an incoherent receipt.
            _ = new AuditReceipt(step.Receipt.Status, step.Receipt.Reason, step.Receipt.WriterId, step.Event);
        }

        Assert.IsTrue(steps.Any(s => s.Receipt.Status == AuditReceiptStatus.Accepted), "the battery must reach at least one ACCEPTED outcome, or it proves nothing");
    }
}
