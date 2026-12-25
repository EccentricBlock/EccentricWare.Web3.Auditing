using System.Text;
using System.Text.Json;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using EccentricWare.Web3.Auditing.Tests.Documentation;

namespace EccentricWare.Web3.Auditing.Tests.Flows;

/// <summary>
/// The synthetic host from <see cref="NoKeyFlowTests"/> over the two writers that keep evidence outside the process: the EF Core writer
/// on a real SQLite file with verified durability, and the JSONL writer. The host gates its action on
/// <c>receipt.IsCommittedFor</c>. There are no keys, no network and no secrets, and nothing here decides a policy: the assessments
/// are given.
/// </summary>
[TestClass]
public sealed class WriterBackedFlowTests
{
    private static EfAuditWriter<AuditTestContext> NewEfWriter(TestContextFactory factory)
    {
        EfAuditWriter<AuditTestContext> writer = new(factory, new EfAuditWriterOptions());

        // What a host does once, when it enables a route that requires durable evidence.
        DocSamples.RequireDurableWriter(writer, writer.WriterId);
        return writer;
    }

    private static bool IsFailingInsert(string text) => text.StartsWith("INSERT", StringComparison.Ordinal);

    // ---- the EF writer over a SQLite file with synchronous FULL: the only writer that can say COMMITTED ----

    [TestMethod]
    [Timeout(60_000)]
    public async Task EfWriter_MatchingApproval_IsCommittedThenDispatchedExactlyOnce_AndBothEventsAreStored()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        PragmaInterceptor full = new("synchronous=FULL");
        EfAuditWriter<AuditTestContext> writer = NewEfWriter(file.NewFactory(b => b.AddInterceptors(full)));
        SyntheticHost host = new(writer, writer.WriterId, requireDurableEvidence: true);

        HostResult result = await host.HandleAsync(SyntheticAssessment.ExactRequest());

        Assert.IsFalse(result.ActionWithheld);
        Assert.AreEqual(1, host.DispatchCalls, "the action is dispatched exactly once");
        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (result.DecisionReceipt.Status, result.DecisionReceipt.Reason));
        Assert.IsTrue(result.DecisionReceipt.IsCommittedFor(writer.WriterId, result.Decision), "the gate that opened is the documented one");
        Assert.AreEqual(AuditReceiptStatus.Committed, result.OutcomeReceipt!.Status);

        Assert.AreEqual(2, file.RowCount());
        Assert.AreEqual(ReferenceEncoder.Encode(result.Decision), Assert.ContainsSingle(file.Records(result.Decision.Scope, result.Decision.EventId)));
        Assert.AreEqual(ReferenceEncoder.Encode(result.Outcome!), Assert.ContainsSingle(file.Records(result.Outcome!.Scope, result.Outcome.EventId)));
        Assert.AreEqual(result.Decision.EventId, result.Outcome.ParentEventId, "the outcome is linked to its decision and never merged with it");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task EfWriter_ADeniedDecision_IsWithheldAndAudited_WithNoOutcomeAndNoDispatch()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = NewEfWriter(file.NewFactory());
        SyntheticHost host = new(writer, writer.WriterId, requireDurableEvidence: true);

        HostResult result = await host.HandleAsync(SyntheticAssessment.OneUnitTooMuch());

        Assert.IsTrue(result.ActionWithheld);
        Assert.AreEqual(0, host.DispatchCalls);
        Assert.IsNull(result.Outcome, "a withheld decision has no outcome event");
        Assert.AreEqual(AuditReceiptStatus.Committed, result.DecisionReceipt.Status, "the denial itself is durable evidence");
        Assert.AreEqual(1, file.RowCount());
        Assert.AreEqual(ReferenceEncoder.Encode(result.Decision), Assert.ContainsSingle(file.Records(result.Decision.Scope, result.Decision.EventId)));
        Assert.AreEqual("deny", file.Row(result.Decision.Scope, result.Decision.EventId)["disposition"]);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task EfWriter_AnUnknownDecision_IsWithheldAndAudited_WithNoOutcomeAndNoDispatch()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = NewEfWriter(file.NewFactory());
        SyntheticHost host = new(writer, writer.WriterId, requireDurableEvidence: true);

        HostResult result = await host.HandleAsync(SyntheticAssessment.MissingEvidence());

        Assert.IsTrue(result.ActionWithheld);
        Assert.AreEqual(0, host.DispatchCalls);
        Assert.IsNull(result.Outcome);
        Assert.AreEqual(AuditDisposition.Unknown, result.Decision.Disposition);
        CollectionAssert.AreEqual(new[] { "PRIOR_ALLOWANCE_MISSING" }, result.Decision.GapCodes.ToArray());
        Assert.AreEqual(AuditReceiptStatus.Committed, result.DecisionReceipt.Status);
        Assert.AreEqual(1, file.RowCount());
        Assert.AreEqual(ReferenceEncoder.Encode(result.Decision), Assert.ContainsSingle(file.Records(result.Decision.Scope, result.Decision.EventId)));
        Assert.AreEqual("unknown", file.Row(result.Decision.Scope, result.Decision.EventId)["disposition"]);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task EfWriter_AnInjectedAuditFailure_WithholdsAMatchingApproval_AndStoresNothing()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        CommandScript script = new() { OnExecuting = (text, _) => IsFailingInsert(text) ? throw new TimeoutException("the database refused the write") : Task.CompletedTask };
        EfAuditWriter<AuditTestContext> writer = NewEfWriter(file.NewFactory(b => b.AddInterceptors(script)));
        SyntheticHost host = new(writer, writer.WriterId, requireDurableEvidence: true);

        HostResult result = await host.HandleAsync(SyntheticAssessment.ExactRequest());

        Assert.IsTrue(result.ActionWithheld, "no COMMITTED receipt, no action");
        Assert.AreEqual(0, host.DispatchCalls);
        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), (result.DecisionReceipt.Status, result.DecisionReceipt.Reason), "the save failed and the resolution read found no row");
        Assert.IsFalse(result.DecisionReceipt.IsCommittedFor(writer.WriterId, result.Decision));
        Assert.AreNotEqual(AuditReceiptStatus.Committed, result.OutcomeReceipt!.Status, "the late NotDispatched outcome could not be stored either, and the withholding still holds");
        Assert.AreEqual(0, file.RowCount());
        Assert.IsGreaterThanOrEqualTo(1, script.Inserts);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task EfWriter_AnUnavailableStore_FailsTheReceiptAndWithholds_AndADeniedDecisionStaysWithheldToo()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        TestContextFactory factory = file.NewFactory();
        factory.FailCreate = _ => new InvalidOperationException("no context can be created");
        EfAuditWriter<AuditTestContext> writer = NewEfWriter(factory);
        SyntheticHost host = new(writer, writer.WriterId, requireDurableEvidence: true);

        HostResult approval = await host.HandleAsync(SyntheticAssessment.ExactRequest());
        HostResult denial = await host.HandleAsync(SyntheticAssessment.OneUnitTooMuch());

        Assert.IsTrue(approval.ActionWithheld);
        Assert.IsTrue(denial.ActionWithheld, "audit failure never turns a refusal into an allowance");
        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable), (approval.DecisionReceipt.Status, approval.DecisionReceipt.Reason));
        Assert.AreEqual(AuditReceiptStatus.Failed, denial.DecisionReceipt.Status);
        Assert.AreEqual(0, host.DispatchCalls);
        Assert.AreEqual(0, file.RowCount());
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task EfWriter_AnUnknownReceipt_WithholdsTheAction_AndARetryOfTheSameEventResolvesAsCommittedDuplicateRetry_AndDispatchesOnce()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        int inserts = 0;
        int selects = 0;
        CommandScript script = new()
        {
            // The first save of the decision reaches the database, so its row is stored, and the acknowledgement is lost. The one
            // resolution read that follows fails too, so the writer cannot know and answers UNKNOWN.
            OnExecuted = (text, _) => IsFailingInsert(text) && Interlocked.Increment(ref inserts) == 1
                ? throw new TimeoutException("the connection dropped after the commit")
                : Task.CompletedTask,
            OnExecuting = (text, _) => text.StartsWith("SELECT", StringComparison.Ordinal) && Interlocked.Increment(ref selects) == 1
                ? throw new IOException("the resolution read failed")
                : Task.CompletedTask,
        };
        EfAuditWriter<AuditTestContext> writer = NewEfWriter(file.NewFactory(b => b.AddInterceptors(script)));
        SyntheticHost host = new(writer, writer.WriterId, requireDurableEvidence: true);
        SyntheticAssessment assessment = SyntheticAssessment.ExactRequest();

        HostResult first = await host.HandleAsync(assessment);

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), (first.DecisionReceipt.Status, first.DecisionReceipt.Reason));
        Assert.IsTrue(first.DecisionReceipt.IsBoundTo(writer.WriterId, first.Decision), "bound to the event, but not COMMITTED");
        Assert.IsTrue(first.ActionWithheld, "UNKNOWN withholds");
        Assert.AreEqual(0, host.DispatchCalls);
        Assert.AreEqual(AuditObservedOutcome.NotDispatched, first.Outcome!.ObservedOutcome, "the late withholding is a separate linked event");
        Assert.HasCount(1, file.Records(first.Decision.Scope, first.Decision.EventId), "the decision row did land, which is why UNKNOWN cannot be trusted either way");

        HostResult retry = await host.RetryAsync(assessment, first);

        Assert.AreEqual(first.Decision.EventId, retry.Decision.EventId, "the retry is the same event");
        Assert.AreEqual(first.Decision, retry.Decision, "and has the same content");
        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry), (retry.DecisionReceipt.Status, retry.DecisionReceipt.Reason));
        Assert.IsTrue(retry.DecisionReceipt.IsCommittedFor(writer.WriterId, retry.Decision));
        Assert.IsFalse(retry.ActionWithheld);
        Assert.AreEqual(1, host.DispatchCalls, "dispatched once across both attempts");
        Assert.AreEqual(AuditObservedOutcome.Succeeded, retry.Outcome!.ObservedOutcome);
        Assert.HasCount(1, file.Records(first.Decision.Scope, first.Decision.EventId), "the decision is stored once, not twice");
        Assert.AreEqual(3, file.RowCount(), "the decision, the late NotDispatched outcome and the Succeeded outcome");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task EfWriter_AWithheldRetryFollowedByASuccessfulRetry_StoresASeparateOutcomeForEachAttempt_AndDispatchesOnce()
    {
        // Three attempts at the same decision. The first two end UNKNOWN (the resolution read fails each time, so the writer cannot
        // know), and each withholds with a late NotDispatched outcome. The third resolves the decision as a duplicate retry, so the
        // action is dispatched and a Succeeded outcome is written. Each attempt needs its own outcome ID: a Succeeded outcome under
        // the ID of an earlier NotDispatched outcome would be a conflict.
        using SqliteFile file = new SqliteFile().CreateSchema();
        int inserts = 0;
        int selects = 0;
        CommandScript script = new()
        {
            OnExecuted = (text, _) => IsFailingInsert(text) && Interlocked.Increment(ref inserts) == 1
                ? throw new TimeoutException("the connection dropped after the commit")
                : Task.CompletedTask,
            OnExecuting = (text, _) => text.StartsWith("SELECT", StringComparison.Ordinal) && Interlocked.Increment(ref selects) <= 2
                ? throw new IOException("the resolution read failed")
                : Task.CompletedTask,
        };
        EfAuditWriter<AuditTestContext> writer = NewEfWriter(file.NewFactory(b => b.AddInterceptors(script)));
        SyntheticHost host = new(writer, writer.WriterId, requireDurableEvidence: true);
        SyntheticAssessment assessment = SyntheticAssessment.ExactRequest();

        HostResult first = await host.HandleAsync(assessment);
        HostResult secondAttempt = await host.RetryAsync(assessment, first);

        Assert.AreEqual(AuditReceiptStatus.Unknown, first.DecisionReceipt.Status);
        Assert.AreEqual(AuditReceiptStatus.Unknown, secondAttempt.DecisionReceipt.Status, "the cause persisted, so the first retry is UNKNOWN again");
        Assert.IsTrue(secondAttempt.ActionWithheld);
        Assert.AreEqual(0, host.DispatchCalls, "nothing was dispatched while the decision was not COMMITTED");

        HostResult thirdAttempt = await host.RetryAsync(assessment, secondAttempt);

        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.DuplicateRetry), (thirdAttempt.DecisionReceipt.Status, thirdAttempt.DecisionReceipt.Reason));
        Assert.IsFalse(thirdAttempt.ActionWithheld);
        Assert.AreEqual(1, host.DispatchCalls, "dispatched once across all three attempts");
        Assert.AreEqual((AuditReceiptStatus.Committed, AuditReceiptReason.Retained), (thirdAttempt.OutcomeReceipt!.Status, thirdAttempt.OutcomeReceipt.Reason), "the Succeeded outcome is a new event, not a conflict with an earlier withheld one");

        string[] outcomeIds = [first.Outcome!.EventId, secondAttempt.Outcome!.EventId, thirdAttempt.Outcome!.EventId];
        Assert.HasCount(3, outcomeIds.Distinct(StringComparer.Ordinal).ToArray(), "every attempt has its own outcome ID");
        Assert.AreEqual(4, file.RowCount(), "one decision and three outcomes (two NotDispatched and one Succeeded)");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task EfWriter_ADatabaseSettingThatCannotBeVerifiedAsDurable_GivesAcceptedAndTheGateWithholds()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = NewEfWriter(file.NewFactory(b => b.AddInterceptors(new PragmaInterceptor("synchronous=NORMAL"))));
        SyntheticHost host = new(writer, writer.WriterId, requireDurableEvidence: true);

        HostResult result = await host.HandleAsync(SyntheticAssessment.ExactRequest());

        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), (result.DecisionReceipt.Status, result.DecisionReceipt.Reason));
        Assert.IsTrue(result.ActionWithheld, "the row is stored, but ACCEPTED is not COMMITTED, so a durable route does not act");
        Assert.AreEqual(0, host.DispatchCalls);
        Assert.AreEqual(2, file.RowCount(), "the decision and the late NotDispatched outcome are stored");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task EfWriter_AMirrorsCommittedReceipt_DoesNotOpenTheGate()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = NewEfWriter(file.NewFactory());
        SyntheticHost host = new(writer, "ef:a-different-writer", requireDurableEvidence: true);

        HostResult result = await host.HandleAsync(SyntheticAssessment.ExactRequest());

        Assert.AreEqual(AuditReceiptStatus.Committed, result.DecisionReceipt.Status);
        Assert.IsTrue(result.ActionWithheld, "the receipt is not from the configured authoritative writer");
        Assert.AreEqual(0, host.DispatchCalls);
    }

    // ---- the JSONL writer: ACCEPTED, never COMMITTED ----

    private static List<string> LinesOf(TempDirectory directory)
    {
        string[] files = Directory.GetFiles(directory.Path, "audit-*.jsonl");
        Assert.HasCount(1, files);
        return [.. File.ReadAllLines(files[0], new UTF8Encoding(false))];
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task JsonlWriter_AGateThatRequiresCommitted_NeverDispatches_BecauseAcceptedIsNotEnough()
    {
        using TempDirectory directory = new();
        using JsonlAuditWriter writer = new(new JsonlAuditWriterOptions { DirectoryPath = directory.Path });
        SyntheticHost host = new(writer, writer.WriterId, requireDurableEvidence: true);

        HostResult result = await host.HandleAsync(SyntheticAssessment.ExactRequest());

        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), (result.DecisionReceipt.Status, result.DecisionReceipt.Reason));
        Assert.IsFalse(result.DecisionReceipt.IsCommittedFor(writer.WriterId, result.Decision));
        Assert.IsTrue(result.ActionWithheld);
        Assert.AreEqual(0, host.DispatchCalls, "no fake invocation");
        Assert.AreEqual(AuditObservedOutcome.NotDispatched, result.Outcome!.ObservedOutcome);
        CollectionAssert.AreEqual(new[] { "AUDIT_NOT_COMMITTED" }, result.Outcome.GapCodes.ToArray());

        // The evidence is still kept, as the decision and the late withholding, one canonical record per line.
        List<string> lines = LinesOf(directory);
        CollectionAssert.AreEqual(new[] { ReferenceEncoder.Encode(result.Decision), ReferenceEncoder.Encode(result.Outcome) }, lines);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void JsonlWriter_IsRejectedWhenAnEnabledRouteRequiresDurableEvidence()
    {
        using TempDirectory directory = new();
        using JsonlAuditWriter writer = new(new JsonlAuditWriterOptions { DirectoryPath = directory.Path });

        InvalidOperationException ex = Assert.ThrowsExactly<InvalidOperationException>(() => DocSamples.RequireDurableWriter(writer, writer.WriterId));

        Assert.Contains("BestEffortPersistent", ex.Message);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task JsonlWriter_ARouteThatDeliberatelyAcceptsBestEffortEvidence_DispatchesOnce_WithAcceptedReceiptsOnly()
    {
        using TempDirectory directory = new();
        using JsonlAuditWriter writer = new(new JsonlAuditWriterOptions { DirectoryPath = directory.Path });
        SyntheticHost host = new(writer, writer.WriterId, requireDurableEvidence: false);

        HostResult result = await host.HandleAsync(SyntheticAssessment.ExactRequest());

        Assert.IsFalse(result.ActionWithheld);
        Assert.AreEqual(1, host.DispatchCalls);
        Assert.AreEqual(AuditReceiptStatus.Accepted, result.DecisionReceipt.Status);
        Assert.AreEqual(AuditReceiptStatus.Accepted, result.OutcomeReceipt!.Status);
        Assert.IsFalse(result.DecisionReceipt.IsCommittedFor(writer.WriterId, result.Decision), "best-effort evidence is a decision the host took, not a durable fact");

        List<string> lines = LinesOf(directory);
        Assert.HasCount(2, lines);
        using JsonDocument decision = JsonDocument.Parse(lines[0]);
        using JsonDocument outcome = JsonDocument.Parse(lines[1]);
        Assert.AreEqual(result.Decision.EventId, decision.RootElement.GetProperty("eventId").GetString());
        Assert.AreEqual(result.Decision.EventId, outcome.RootElement.GetProperty("parentEventId").GetString());
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task JsonlWriter_ADeniedAndAnUnknownDecision_AreWithheldAndKeptInTheFile_OnABestEffortRouteToo()
    {
        using TempDirectory directory = new();
        using JsonlAuditWriter writer = new(new JsonlAuditWriterOptions { DirectoryPath = directory.Path });
        SyntheticHost host = new(writer, writer.WriterId, requireDurableEvidence: false);

        HostResult denied = await host.HandleAsync(SyntheticAssessment.OneUnitTooMuch());
        HostResult unknown = await host.HandleAsync(SyntheticAssessment.MissingEvidence());

        Assert.IsTrue(denied.ActionWithheld);
        Assert.IsTrue(unknown.ActionWithheld);
        Assert.AreEqual(0, host.DispatchCalls);
        CollectionAssert.AreEqual(new[] { ReferenceEncoder.Encode(denied.Decision), ReferenceEncoder.Encode(unknown.Decision) }, LinesOf(directory));
    }
}
