namespace EccentricWare.Web3.Auditing.Tests.Writer;

[TestClass]
public sealed class AuditReceiptTests
{
    [TestMethod]
    public void PublicConstructor_ValidatesEveryArgument()
    {
        AuditReceipt ok = new(AuditReceiptStatus.Committed, AuditReceiptReason.Retained, "durable-1", "tenant-a", "evt-1");

        Assert.AreEqual(AuditReceiptStatus.Committed, ok.Status);
        Assert.AreEqual("durable-1", ok.WriterId);

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new AuditReceipt((AuditReceiptStatus)9, AuditReceiptReason.Retained, "w", "s", "e"));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new AuditReceipt(AuditReceiptStatus.Failed, (AuditReceiptReason)99, "w", "s", "e"));
        Assert.ThrowsExactly<ArgumentNullException>(() => new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.None, null!, "s", "e"));
        Assert.ThrowsExactly<ArgumentNullException>(() => new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.None, "w", null!, "e"));
        Assert.ThrowsExactly<ArgumentNullException>(() => new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.None, "w", "s", null!));
        Assert.ThrowsExactly<ArgumentException>(() => new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.None, "bad writer", "s", "e"));
        Assert.ThrowsExactly<ArgumentException>(() => new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.None, "w", "s\n", "e"));
        Assert.ThrowsExactly<ArgumentException>(() => new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.None, "w", "s", ""));
    }

    private static readonly AuditReceiptReason[] FailedReasons =
        [AuditReceiptReason.None, AuditReceiptReason.Cancelled, AuditReceiptReason.Conflict, AuditReceiptReason.EventTooLarge];

    private static readonly AuditReceiptReason[] SuccessReasons =
        [AuditReceiptReason.None, AuditReceiptReason.Retained, AuditReceiptReason.DuplicateRetry];

    [TestMethod]
    public void EveryStatusReasonCombination_IsAcceptedOnlyWhenCoherent()
    {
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
                    AuditReceipt ok = new(status, reason, "w", "s", "e");
                    Assert.AreEqual(status, ok.Status);
                    Assert.AreEqual(reason, ok.Reason);
                }
                else
                {
                    ArgumentException ex = Assert.ThrowsExactly<ArgumentException>(() => new AuditReceipt(status, reason, "w", "s", "e"), $"{status}/{reason}");
                    Assert.AreEqual("reason", ex.ParamName);
                }
            }
        }
    }

    [TestMethod]
    public void IncoherentReceipts_ThatWouldLieAboutRetention_AreRejected()
    {
        Assert.ThrowsExactly<ArgumentException>(() => new AuditReceipt(AuditReceiptStatus.Committed, AuditReceiptReason.Cancelled, "w", "s", "e"));
        Assert.ThrowsExactly<ArgumentException>(() => new AuditReceipt(AuditReceiptStatus.Accepted, AuditReceiptReason.Conflict, "w", "s", "e"));
        Assert.ThrowsExactly<ArgumentException>(() => new AuditReceipt(AuditReceiptStatus.Accepted, AuditReceiptReason.EventTooLarge, "w", "s", "e"));
        Assert.ThrowsExactly<ArgumentException>(() => new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.Retained, "w", "s", "e"));
        Assert.ThrowsExactly<ArgumentException>(() => new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.DuplicateRetry, "w", "s", "e"));
        Assert.ThrowsExactly<ArgumentException>(() => new AuditReceipt(AuditReceiptStatus.Unknown, AuditReceiptReason.Retained, "w", "s", "e"));
    }

    [TestMethod]
    public void IncoherenceMessage_NamesOnlyTheEnumValues()
    {
        ArgumentException ex = Assert.ThrowsExactly<ArgumentException>(() => new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.Retained, "writer-secret-ish", "scope-x", "evt-x"));

        Assert.Contains("Retained", ex.Message);
        Assert.Contains("Failed", ex.Message);
        Assert.DoesNotContain("evt-x", ex.Message);
        Assert.DoesNotContain("scope-x", ex.Message);
    }

    [TestMethod]
    public void AnyoneCanCreateAReceipt_SoOnlyTheWriterIdBindingIdentifiesTheIssuer()
    {
        // A receipt proves nothing about its issuer beyond the WriterId string. This is why the documentation tells hosts
        // to take receipts only from the writer instance they hold and compare WriterId with the configured identity.
        AuditReceipt forged = new(AuditReceiptStatus.Committed, AuditReceiptReason.Retained, "durable-1", "tenant-a", "evt-1");
        Web3AuditEvent entry = TestEvents.Decision("evt-1");

        Assert.IsTrue(forged.IsBoundTo("durable-1", entry));
        Assert.IsFalse(forged.IsBoundTo("durable-2", entry));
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
