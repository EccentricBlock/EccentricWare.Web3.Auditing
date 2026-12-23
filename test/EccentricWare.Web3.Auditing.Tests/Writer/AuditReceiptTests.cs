namespace EccentricWare.Web3.Auditing.Tests.Writer;

[TestClass]
public sealed class AuditReceiptTests
{
    // The documented matrix, written out by hand and not derived from the code: a FAILED receipt means this append stored
    // nothing, so it allows every reason that says so; ACCEPTED and COMMITTED allow the reasons that say it was stored.
    private static readonly AuditReceiptReason[] FailedReasons =
    [
        AuditReceiptReason.None, AuditReceiptReason.Cancelled, AuditReceiptReason.Conflict, AuditReceiptReason.EventTooLarge,
        AuditReceiptReason.Saturated, AuditReceiptReason.StorageUnavailable,
    ];

    private static readonly AuditReceiptReason[] SuccessReasons =
        [AuditReceiptReason.None, AuditReceiptReason.Retained, AuditReceiptReason.DuplicateRetry];

    private static AuditReceipt Receipt(AuditReceiptStatus status, Web3AuditEvent entry, string writerId = "durable-1") =>
        new(status, status == AuditReceiptStatus.Failed || status == AuditReceiptStatus.Unknown ? AuditReceiptReason.None : AuditReceiptReason.Retained, writerId, entry);

    [TestMethod]
    public void PublicConstructor_ValidatesEveryArgument()
    {
        Web3AuditEvent entry = TestEvents.Decision("evt-1");
        AuditReceipt ok = new(AuditReceiptStatus.Committed, AuditReceiptReason.Retained, "durable-1", entry);

        Assert.AreEqual(AuditReceiptStatus.Committed, ok.Status);
        Assert.AreEqual("durable-1", ok.WriterId);

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new AuditReceipt((AuditReceiptStatus)9, AuditReceiptReason.Retained, "w", entry));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new AuditReceipt(AuditReceiptStatus.Failed, (AuditReceiptReason)99, "w", entry));
        Assert.ThrowsExactly<ArgumentNullException>(() => new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.None, null!, entry));
        Assert.ThrowsExactly<ArgumentNullException>(() => new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.None, "w", null!));
        Assert.ThrowsExactly<ArgumentException>(() => new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.None, "bad writer", entry));
        Assert.ThrowsExactly<ArgumentException>(() => new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.None, "", entry));
    }

    [TestMethod]
    public void EveryStatusReasonCombination_IsAcceptedOnlyWhenCoherent()
    {
        Web3AuditEvent entry = TestEvents.Decision("evt-1");
        foreach (AuditReceiptStatus status in Enum.GetValues<AuditReceiptStatus>())
        {
            foreach (AuditReceiptReason reason in Enum.GetValues<AuditReceiptReason>())
            {
                bool coherent = status switch
                {
                    AuditReceiptStatus.Failed => FailedReasons.Contains(reason),
                    AuditReceiptStatus.Accepted or AuditReceiptStatus.Committed => SuccessReasons.Contains(reason),
                    _ => reason == AuditReceiptReason.None,
                };

                if (coherent)
                {
                    AuditReceipt ok = new(status, reason, "w", entry);
                    Assert.AreEqual(status, ok.Status);
                    Assert.AreEqual(reason, ok.Reason);
                }
                else
                {
                    ArgumentException ex = Assert.ThrowsExactly<ArgumentException>(() => new AuditReceipt(status, reason, "w", entry), $"{status}/{reason}");
                    Assert.AreEqual("reason", ex.ParamName);
                }
            }
        }
    }

    [TestMethod]
    public void TheMatrixCoversEveryDefinedReason_SoANewReasonCannotBeAddedWithoutDeciding()
    {
        // Every defined reason must be in exactly one of the hand-written lists (None is in both), so adding a reason to the
        // enum fails here until the matrix, this test and the documentation say which statuses may carry it.
        AuditReceiptReason[] listed = [.. FailedReasons.Union(SuccessReasons)];

        CollectionAssert.AreEquivalent(Enum.GetValues<AuditReceiptReason>(), listed);
    }

    [TestMethod]
    public void TheNewReasons_SaturatedAndStorageUnavailable_AreCoherentOnlyWithFailed()
    {
        Web3AuditEvent entry = TestEvents.Decision("evt-1");

        foreach (AuditReceiptReason reason in new[] { AuditReceiptReason.Saturated, AuditReceiptReason.StorageUnavailable })
        {
            AuditReceipt failed = new(AuditReceiptStatus.Failed, reason, "w", entry);
            Assert.AreEqual(reason, failed.Reason);
            Assert.AreEqual(AuditReceiptStatus.Failed, failed.Status);

            // Nothing was stored, so the receipt may not claim success, and UNKNOWN means it may have been stored: not this.
            foreach (AuditReceiptStatus status in new[] { AuditReceiptStatus.Accepted, AuditReceiptStatus.Committed, AuditReceiptStatus.Unknown })
            {
                ArgumentException ex = Assert.ThrowsExactly<ArgumentException>(() => new AuditReceipt(status, reason, "w", entry), $"{status}/{reason}");
                Assert.AreEqual("reason", ex.ParamName);
            }
        }
    }

    [TestMethod]
    public void TheNewReasons_AreNeverCommittedFor_AndPassNoGate()
    {
        Web3AuditEvent entry = TestEvents.Decision("evt-1");

        foreach (AuditReceiptReason reason in new[] { AuditReceiptReason.Saturated, AuditReceiptReason.StorageUnavailable })
        {
            AuditReceipt failed = new(AuditReceiptStatus.Failed, reason, "durable-1", entry);

            Assert.IsTrue(failed.IsBoundTo("durable-1", entry), "it is still a receipt for this event");
            Assert.IsFalse(failed.IsCommittedFor("durable-1", entry), reason.ToString());
        }
    }

    [TestMethod]
    public void IncoherentReceipts_ThatWouldLieAboutRetention_AreRejected()
    {
        Web3AuditEvent entry = TestEvents.Decision("evt-1");

        Assert.ThrowsExactly<ArgumentException>(() => new AuditReceipt(AuditReceiptStatus.Committed, AuditReceiptReason.Cancelled, "w", entry));
        Assert.ThrowsExactly<ArgumentException>(() => new AuditReceipt(AuditReceiptStatus.Accepted, AuditReceiptReason.Conflict, "w", entry));
        Assert.ThrowsExactly<ArgumentException>(() => new AuditReceipt(AuditReceiptStatus.Accepted, AuditReceiptReason.EventTooLarge, "w", entry));
        Assert.ThrowsExactly<ArgumentException>(() => new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.Retained, "w", entry));
        Assert.ThrowsExactly<ArgumentException>(() => new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.DuplicateRetry, "w", entry));
        Assert.ThrowsExactly<ArgumentException>(() => new AuditReceipt(AuditReceiptStatus.Unknown, AuditReceiptReason.Retained, "w", entry));
    }

    [TestMethod]
    public void IncoherenceMessage_NamesOnlyTheEnumValues()
    {
        Web3AuditEvent entry = TestEvents.Decision("evt-x", "scope-x");
        ArgumentException ex = Assert.ThrowsExactly<ArgumentException>(() => new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.Retained, "writer-x", entry));

        Assert.Contains("Retained", ex.Message);
        Assert.Contains("Failed", ex.Message);
        Assert.DoesNotContain("evt-x", ex.Message);
        Assert.DoesNotContain("scope-x", ex.Message);
        Assert.DoesNotContain("writer-x", ex.Message);
    }

    [TestMethod]
    public void TheReceipt_CopiesTheIdentityAndFingerprintOfTheEvent()
    {
        Web3AuditEvent entry = (EventSpec.Decision() with { ItemOrdinal = 7, AttemptId = "attempt-9", OperationId = "op-77" }).Build();

        AuditReceipt receipt = Receipt(AuditReceiptStatus.Committed, entry);

        Assert.AreEqual(entry.Scope, receipt.Scope);
        Assert.AreEqual(entry.EventId, receipt.EventId);
        Assert.AreEqual(Web3AuditEventKind.Decision, receipt.Kind);
        Assert.AreEqual("op-77", receipt.OperationId);
        Assert.AreEqual(7, receipt.ItemOrdinal);
        Assert.AreEqual("attempt-9", receipt.AttemptId);
        Assert.AreEqual(entry.ContentFingerprint, receipt.ContentFingerprint);
    }

    [TestMethod]
    public void IsBoundTo_AcceptsTheSameEventAndAnEqualRebuiltEvent()
    {
        EventSpec spec = EventSpec.Decision() with { FindingCodes = ["TX-01"] };
        Web3AuditEvent original = spec.Build();
        AuditReceipt receipt = Receipt(AuditReceiptStatus.Committed, original);

        Assert.IsTrue(receipt.IsBoundTo("durable-1", original));
        Assert.IsTrue(receipt.IsBoundTo("durable-1", spec.Build()), "an equal rebuilt event has the same fingerprint");
    }

    [TestMethod]
    public void IsBoundTo_RejectsAnyEventThatDiffersFromTheOneTheReceiptIsFor()
    {
        EventSpec spec = EventSpec.Decision() with { FindingCodes = ["TX-01"] };
        Web3AuditEvent original = spec.Build();
        AuditReceipt receipt = Receipt(AuditReceiptStatus.Committed, original);

        (string Name, EventSpec Variant)[] differing =
        [
            ("disposition", spec with { Disposition = AuditDisposition.Deny }),
            ("observedAt", spec with { ObservedAt = spec.ObservedAt.AddMilliseconds(1) }),
            ("attempt", spec with { AttemptId = "attempt-2" }),
            ("item", spec with { ItemOrdinal = 1 }),
            ("operation", spec with { OperationId = "op-other" }),
            ("kind", spec with { Kind = Web3AuditEventKind.Verification, Disposition = AuditDisposition.None }),
            ("scope", spec with { Scope = "tenant-b" }),
            ("eventId", spec with { EventId = "evt-other" }),
            ("content", spec with { FindingCodes = ["TX-02"] }),
            ("producer", spec with { Producer = "other" }),
        ];

        foreach ((string name, EventSpec variant) in differing)
        {
            Assert.IsFalse(receipt.IsBoundTo("durable-1", variant.Build()), $"a receipt for the original bound to an event with a different {name}");
        }

        Assert.IsFalse(receipt.IsBoundTo("durable-2", original), "wrong writer");
        Assert.IsFalse(receipt.IsBoundTo("DURABLE-1", original), "ordinal comparison");
    }

    [TestMethod]
    public void IsBoundTo_IgnoresTheStatus_SoItIsNotProofOfCommit()
    {
        Web3AuditEvent entry = TestEvents.Decision("evt-1");

        foreach (AuditReceiptStatus status in Enum.GetValues<AuditReceiptStatus>())
        {
            Assert.IsTrue(Receipt(status, entry).IsBoundTo("durable-1", entry), status.ToString());
        }
    }

    [TestMethod]
    public void IsCommittedFor_RequiresCommittedAndTheBinding()
    {
        Web3AuditEvent entry = TestEvents.Decision("evt-1");
        Web3AuditEvent other = (EventSpec.Decision() with { EventId = "evt-1", Disposition = AuditDisposition.Deny }).Build();

        Assert.IsTrue(Receipt(AuditReceiptStatus.Committed, entry).IsCommittedFor("durable-1", entry));
        Assert.IsFalse(Receipt(AuditReceiptStatus.Accepted, entry).IsCommittedFor("durable-1", entry));
        Assert.IsFalse(Receipt(AuditReceiptStatus.Failed, entry).IsCommittedFor("durable-1", entry));
        Assert.IsFalse(Receipt(AuditReceiptStatus.Unknown, entry).IsCommittedFor("durable-1", entry));
        Assert.IsFalse(Receipt(AuditReceiptStatus.Committed, entry).IsCommittedFor("mirror-1", entry), "another writer");
        Assert.IsFalse(Receipt(AuditReceiptStatus.Committed, entry).IsCommittedFor("durable-1", other), "same key, different content");
        Assert.ThrowsExactly<ArgumentNullException>(() => Receipt(AuditReceiptStatus.Committed, entry).IsCommittedFor(null!, entry));
        Assert.ThrowsExactly<ArgumentNullException>(() => Receipt(AuditReceiptStatus.Committed, entry).IsCommittedFor("durable-1", null!));
    }

    [TestMethod]
    public void BindingChecks_ThrowOnNullArguments()
    {
        Web3AuditEvent entry = TestEvents.Decision("evt-1");
        AuditReceipt receipt = Receipt(AuditReceiptStatus.Committed, entry);

        Assert.ThrowsExactly<ArgumentNullException>(() => receipt.IsBoundTo(null!, entry));
        Assert.ThrowsExactly<ArgumentNullException>(() => receipt.IsBoundTo("durable-1", null!));
    }

    [TestMethod]
    public async Task KnownLimit_ReceiptsAreNotAuthenticated_TwoWritersSharingAnIdBindEachOthersReceipts()
    {
        // Documented limits, asserted so they stay documented: a receipt is a plain object that any code can create, and the
        // WriterId is only a string. The host must give writers unique identities and take receipts from the instance it holds.
        MemoryAuditWriter writerA = TestEvents.Writer(writerId: "shared-id");
        MemoryAuditWriter writerB = TestEvents.Writer(writerId: "shared-id");
        Web3AuditEvent entry = TestEvents.Decision("evt-1");

        AuditReceipt fromA = await writerA.WriteAsync(entry, CancellationToken.None);
        AuditReceipt forged = new(AuditReceiptStatus.Committed, AuditReceiptReason.Retained, "shared-id", entry);

        Assert.IsTrue(fromA.IsBoundTo(writerB.WriterId, entry), "indistinguishable by identity");
        Assert.IsTrue(forged.IsCommittedFor("shared-id", entry), "a hand-made receipt passes the check");
        Assert.IsEmpty(writerB.GetRetainedEvents(), "although writer B never saw the event");
    }

    [TestMethod]
    public void ReceiptsAreReadOnly()
    {
        foreach (System.Reflection.PropertyInfo p in typeof(AuditReceipt).GetProperties())
        {
            Assert.IsNull(p.SetMethod, p.Name);
        }

        Assert.IsTrue(typeof(AuditReceipt).IsSealed);
    }
}
