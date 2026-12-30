using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EccentricWare.Web3.Auditing.Tests.Writer;

/// <summary>
/// The log mirror writer: its receipts, what each content level puts into the log (and what it keeps out), what a disabled and a
/// failing logger do, and what it allocates.
/// </summary>
[TestClass]
public sealed class LogMirrorAuditWriterTests
{
    private const string Canary = "canary";
    private const int CanaryOrdinal = 918273;

    private static readonly string[] OutcomeFields = ["WriterId", "Kind", "Disposition", "ObservedOutcome", "ActionWithheld", "EncodedSize"];

    private static readonly string[] KeyFields = [.. OutcomeFields, "Scope", "AuditEventId", "OperationId", "ItemOrdinal", "AttemptId", "Producer", "ParentEventId"];

    private static readonly string[] FullFields =
    [
        .. KeyFields, "FindingCodes", "GapCodes", "EvidenceReferences", "RequestReference", "ExpectationReference", "PolicyReference", "FactsReference",
        "EngineReference", "PackReference", "ContentFingerprint", "CanonicalRecord",
    ];

    // Every string the event holds is a canary, split into what finds the event again and what it says.
    private static readonly string[] KeyCanaries =
        ["canary-scope-7f3a", "canary-producer-7f3a", "canary-event-7f3a", "canary-operation-7f3a", "canary-attempt-7f3a", "canary-parent-7f3a"];

    private static readonly string[] ContentCanaries =
    [
        "canary-request-7f3a", "canary-expectation-7f3a", "canary-policy-7f3a", "canary-facts-7f3a", "canary-engine-7f3a", "canary-pack-7f3a",
        "CANARY_FINDING_7F3A", "CANARY_GAP_7F3A", "canary-evidence-7f3a", "canary-evidence-two",
    ];

    internal static Web3AuditEvent CanaryEvent() => new EventSpec
    {
        Scope = KeyCanaries[0],
        Producer = KeyCanaries[1],
        EventId = KeyCanaries[2],
        OperationId = KeyCanaries[3],
        AttemptId = KeyCanaries[4],
        ParentEventId = KeyCanaries[5],
        ItemOrdinal = CanaryOrdinal,
        Disposition = AuditDisposition.Deny,
        ActionWithheld = true,
        RequestReference = ContentCanaries[0],
        ExpectationReference = ContentCanaries[1],
        PolicyReference = ContentCanaries[2],
        FactsReference = ContentCanaries[3],
        EngineReference = ContentCanaries[4],
        PackReference = ContentCanaries[5],
        FindingCodes = [ContentCanaries[6]],
        GapCodes = [ContentCanaries[7]],
        EvidenceReferences = [ContentCanaries[8], ContentCanaries[9]],
    }.Build();

    private static LogMirrorAuditWriter Mirror(ILoggerFactory factory, LogMirrorContent content = LogMirrorContent.Outcome, string? writerId = null) =>
        new(new LogMirrorAuditWriterOptions { LoggerFactory = factory, Content = content, WriterId = writerId });

    private static async Task<CapturedEntry> OneEntryAsync(LogMirrorContent content, Web3AuditEvent entry)
    {
        CapturingLogger log = new();
        AuditReceipt receipt = await Mirror(log, content, "log:test").WriteAsync(entry, CancellationToken.None);
        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status);
        return Assert.ContainsSingle(log.Entries);
    }

    private static string Text(object? value) => value switch
    {
        null => "(null)",
        IEnumerable<string> items => string.Join('|', items),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };

    [TestMethod]
    [Timeout(60_000)]
    public void TheCanaryEvent_FillsEveryTextFieldTheEventHas_SoNoneEscapesTheSentinelTests()
    {
        // A new text field of the event fails here until the sentinel tests carry it.
        Web3AuditEvent entry = CanaryEvent();
        foreach (PropertyInfo property in typeof(Web3AuditEvent).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.PropertyType == typeof(string))
            {
                Assert.Contains(Canary, (string?)property.GetValue(entry) ?? $"(unset {property.Name})", StringComparison.OrdinalIgnoreCase, property.Name);
            }
            else if (property.PropertyType == typeof(ImmutableArray<string>))
            {
                ImmutableArray<string> items = (ImmutableArray<string>)property.GetValue(entry)!;
                Assert.IsNotEmpty(items, property.Name);
                Assert.IsTrue(items.All(item => item.Contains(Canary, StringComparison.OrdinalIgnoreCase)), property.Name);
            }
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheOptions_AreRefusedWhenTheyAreInvalid_WithoutEchoingTheValue_AndBeforeALoggerIsCreated()
    {
        CapturingLogger log = new();

        Assert.AreEqual("options", Assert.ThrowsExactly<ArgumentNullException>(() => new LogMirrorAuditWriter(null!)).ParamName);
        Assert.AreEqual("LoggerFactory", Assert.ThrowsExactly<ArgumentNullException>(() => Mirror(null!)).ParamName);
        foreach (int undefined in new[] { -1, 3, int.MaxValue })
        {
            Assert.AreEqual("Content", Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Mirror(log, (LogMirrorContent)undefined)).ParamName);
        }

        ArgumentException invalid = Assert.ThrowsExactly<ArgumentException>(() => Mirror(log, writerId: "canary writer"));
        Assert.AreEqual("WriterId", invalid.ParamName);
        Assert.DoesNotContain(Canary, invalid.Message);
        Assert.IsEmpty(log.Categories);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheWriter_AsksTheFactoryForOneLogger_UnderItsCategory()
    {
        CapturingLogger log = new();

        _ = Mirror(log);

        Assert.AreEqual("EccentricWare.Web3.Auditing.Mirror", LogMirrorAuditWriter.CategoryName);
        CollectionAssert.AreEqual(new[] { LogMirrorAuditWriter.CategoryName }, log.Categories.ToArray());
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheWriter_ReportsItsIdentityAndVolatile_ThroughTheInterface()
    {
        CapturingLogger log = new();

        IAuditWriter generated = ViaInterface.Of(Mirror(log));
        IAuditWriter another = ViaInterface.Of(Mirror(log));
        IAuditWriter configured = ViaInterface.Of(Mirror(log, writerId: "log:configured"));

        Assert.IsNotNull(generated.WriterId);
        Assert.StartsWith("log:", generated.WriterId);
        Assert.AreEqual(36, generated.WriterId.Length, "log: and 32 hexadecimal digits");
        Assert.IsTrue(generated.WriterId[4..].All(char.IsAsciiHexDigit));
        Assert.AreNotEqual(generated.WriterId, another.WriterId);
        Assert.AreEqual("log:configured", configured.WriterId);
        Assert.AreEqual(AuditWriterDurability.Volatile, generated.Durability);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ANullEntry_ThrowsBeforeATaskIsReturned_AndNothingIsLogged()
    {
        CapturingLogger log = new();
        LogMirrorAuditWriter writer = Mirror(log);

#pragma warning disable CA2012 // The call must throw before there is a value task to use.
        ArgumentNullException thrown = Assert.ThrowsExactly<ArgumentNullException>(() => { _ = writer.WriteAsync(null!, CancellationToken.None); });
#pragma warning restore CA2012

        Assert.AreEqual("entry", thrown.ParamName);
        Assert.IsEmpty(log.Entries);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ACancelledToken_IsFailedAsCancelled_AndTheLoggerIsNotAsked_EvenWhenItIsDisabled()
    {
        foreach (CapturingLogger log in new[] { new CapturingLogger(), new CapturingLogger { MinimumLevel = LogLevel.None }, new CapturingLogger { ThrowOnIsEnabled = new InvalidOperationException() } })
        {
            Web3AuditEvent entry = TestEvents.Decision("evt-1");

            AuditReceipt receipt = await Mirror(log).WriteAsync(entry, new CancellationToken(true));

            Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled), (receipt.Status, receipt.Reason));
            Assert.IsEmpty(log.Entries);
            Assert.IsEmpty(log.LevelsAsked);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ADisabledLevel_IsFailedAsStorageUnavailable_AndNothingIsEmitted()
    {
        CapturingLogger off = new() { MinimumLevel = LogLevel.Warning };
        CapturingLogger underAFactory = new();
        using LoggerFactory filtered = new([new CapturingLoggerProvider(underAFactory)], new LoggerFilterOptions { MinLevel = LogLevel.Warning });
        Web3AuditEvent entry = TestEvents.Decision("evt-1");

        foreach (ILoggerFactory factory in new ILoggerFactory[] { off, filtered, NullLoggerFactory.Instance })
        {
            foreach (LogMirrorContent content in Enum.GetValues<LogMirrorContent>())
            {
                AuditReceipt receipt = await Mirror(factory, content).WriteAsync(entry, CancellationToken.None);

                Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable), (receipt.Status, receipt.Reason), $"{factory.GetType().Name} {content}");
            }
        }

        Assert.IsEmpty(off.Entries);
        Assert.IsEmpty(underAFactory.Entries);
        Assert.IsTrue(off.LevelsAsked.All(level => level == LogLevel.Information), "the level asked about is the level of the entry");
        Assert.HasCount(3, off.LevelsAsked);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AFilterOnTheWiderCategory_AlsoDisablesTheMirror_AndAMoreSpecificOneEnablesItAgain()
    {
        // The diagnostics category is a prefix of the mirror's, so a host's filter for it covers both. The logging page says so.
        CapturingLogger sink = new();
        LoggerFilterOptions options = new() { MinLevel = LogLevel.Information };
        options.Rules.Add(new LoggerFilterRule(null, "EccentricWare.Web3.Auditing", LogLevel.Warning, null));
        using LoggerFactory narrowed = new([new CapturingLoggerProvider(sink)], options);
        Web3AuditEvent entry = TestEvents.Decision("evt-1");

        AuditReceipt receipt = await Mirror(narrowed).WriteAsync(entry, CancellationToken.None);
        Assert.AreEqual(AuditReceiptReason.StorageUnavailable, receipt.Reason);

        options.Rules.Add(new LoggerFilterRule(null, LogMirrorAuditWriter.CategoryName, LogLevel.Information, null));
        using LoggerFactory restored = new([new CapturingLoggerProvider(sink)], options);
        receipt = await Mirror(restored).WriteAsync(entry, CancellationToken.None);
        Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status);
        Assert.AreEqual(LogMirrorAuditWriter.CategoryName, Assert.ContainsSingle(sink.Entries).Category);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AReturnedLogCall_IsAcceptedAsRetained_WithOneInformationEntry_WhoseIdAndNameAreFixedByTheContentLevel()
    {
        foreach ((LogMirrorContent content, int id, string name) in new[]
        {
            (LogMirrorContent.Outcome, 1000, "AuditMirrorOutcome"),
            (LogMirrorContent.Keys, 1001, "AuditMirrorKeys"),
            (LogMirrorContent.Full, 1002, "AuditMirrorFull"),
        })
        {
            CapturingLogger log = new();
            LogMirrorAuditWriter writer = Mirror(log, content);
            Web3AuditEvent entry = CanaryEvent();

            AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);

            Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason));
            Assert.IsTrue(receipt.IsBoundTo(writer.WriterId, entry));
            Assert.IsFalse(receipt.IsCommittedFor(writer.WriterId, entry), "a mirror's receipt never opens a durable gate");
            CapturedEntry captured = Assert.ContainsSingle(log.Entries);
            Assert.AreEqual(LogLevel.Information, captured.Level);
            Assert.AreEqual(id, captured.Id.Id);
            Assert.AreEqual(name, captured.Id.Name);
            Assert.AreEqual(LogMirrorAuditWriter.CategoryName, captured.Category);
            Assert.IsNull(captured.Exception);
            Assert.IsEmpty(captured.Scopes, "no log scope is opened");
            Assert.AreEqual(0L, writer.LoggingFailures);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheSameEventAgain_AndDifferentContentUnderItsKey_AreLoggedAndAcceptedEveryTime()
    {
        // The mirror keeps no key set: it is the one writer without idempotency by key and conflict on different content.
        CapturingLogger log = new();
        LogMirrorAuditWriter writer = Mirror(log, LogMirrorContent.Keys);
        Web3AuditEvent first = TestEvents.Decision("evt-1");
        Web3AuditEvent conflicting = (EventSpec.Decision() with { EventId = "evt-1", FindingCodes = ["X"] }).Build();

        foreach (Web3AuditEvent entry in new[] { first, first, TestEvents.Decision("evt-1"), conflicting })
        {
            AuditReceipt receipt = await writer.WriteAsync(entry, CancellationToken.None);

            Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason));
        }

        Assert.HasCount(4, log.Entries);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ATokenCancelledWhileTheLoggerRuns_DoesNotChangeTheReceipt()
    {
        using CancellationTokenSource source = new();
        CapturingLogger log = new() { OnLog = source.Cancel };

        AuditReceipt receipt = await Mirror(log).WriteAsync(TestEvents.Decision("evt-1"), source.Token);

        Assert.IsTrue(source.IsCancellationRequested);
        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), (receipt.Status, receipt.Reason));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ALoggerThatThrows_FromIsEnabledOrFromLog_IsUnknown_NothingEscapes_AndTheNextWriteWorks()
    {
        CapturingLogger fromLog = new() { ThrowOnLog = new InvalidOperationException("sink failed") };
        CapturingLogger fromIsEnabled = new() { ThrowOnIsEnabled = new ObjectDisposedException("sink") };
        Web3AuditEvent entry = TestEvents.Decision("evt-1");

        foreach (CapturingLogger log in new[] { fromLog, fromIsEnabled })
        {
            LogMirrorAuditWriter writer = Mirror(log);

            ValueTask<AuditReceipt> pending = writer.WriteAsync(entry, CancellationToken.None);

            Assert.IsTrue(pending.IsCompletedSuccessfully, "the exception reaches neither the caller nor the task");
            AuditReceipt receipt = await pending;
            Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), (receipt.Status, receipt.Reason));
            Assert.IsTrue(receipt.IsBoundTo(writer.WriterId, entry));
            Assert.AreEqual(1L, writer.LoggingFailures);

            log.ThrowOnLog = null;
            log.ThrowOnIsEnabled = null;
            receipt = await writer.WriteAsync(entry, CancellationToken.None);
            Assert.AreEqual(AuditReceiptStatus.Accepted, receipt.Status);
            Assert.AreEqual(1L, writer.LoggingFailures);
        }

        Assert.HasCount(2, fromLog.Entries, "the failed call had emitted: that is why the receipt is UNKNOWN");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task LoggingFailures_CountsEveryWriteTheLoggerThrewIn_AndNoOtherOutcome()
    {
        CapturingLogger log = new() { MinimumLevel = LogLevel.Warning };
        LogMirrorAuditWriter writer = Mirror(log);
        LogMirrorAuditWriter other = Mirror(log);
        Web3AuditEvent entry = TestEvents.Decision("evt-1");

        // A category that is not enabled, a cancelled token and a write that succeeds are no failure of the logger.
        Assert.AreEqual(AuditReceiptReason.StorageUnavailable, (await writer.WriteAsync(entry, CancellationToken.None)).Reason);
        Assert.AreEqual(AuditReceiptReason.Cancelled, (await writer.WriteAsync(entry, new CancellationToken(canceled: true))).Reason);
        log.MinimumLevel = LogLevel.Information;
        Assert.AreEqual(AuditReceiptStatus.Accepted, (await writer.WriteAsync(entry, CancellationToken.None)).Status);
        Assert.AreEqual(0L, writer.LoggingFailures);

        log.ThrowOnLog = new InvalidOperationException("sink failed");
        for (int i = 1; i <= 3; i++)
        {
            Assert.AreEqual(AuditReceiptStatus.Unknown, (await writer.WriteAsync(entry, CancellationToken.None)).Status);
            Assert.AreEqual(i, writer.LoggingFailures);
        }

        Assert.AreEqual(0L, other.LoggingFailures, "each writer counts its own");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AProviderThatThrows_UnderARealLoggerFactory_IsUnknown()
    {
        foreach (bool fromIsEnabled in new[] { false, true })
        {
            using LoggerFactory factory = new([new ThrowingLoggerProvider(fromIsEnabled)]);
            LogMirrorAuditWriter writer = Mirror(factory);

            AuditReceipt receipt = await writer.WriteAsync(TestEvents.Decision("evt-1"), CancellationToken.None);

            Assert.AreEqual(AuditReceiptStatus.Unknown, receipt.Status, $"IsEnabled throws: {fromIsEnabled}");
            Assert.AreEqual(1L, writer.LoggingFailures);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheOutcomeLevel_PutsNoScopeIdentifierCodeReferenceFingerprintOrRecordAnywhereInTheEntry()
    {
        Web3AuditEvent entry = CanaryEvent();

        CapturedEntry captured = await OneEntryAsync(LogMirrorContent.Outcome, entry);

        CollectionAssert.AreEqual(OutcomeFields, captured.Fields);
        string everything = captured.Everything();
        Assert.DoesNotContain(Canary, everything, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(CanaryOrdinal.ToString(CultureInfo.InvariantCulture), everything);
        Assert.DoesNotContain(entry.ContentFingerprint.ToString("x16", CultureInfo.InvariantCulture), everything);
        Assert.DoesNotContain(entry.ObservedAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture), everything);
        CollectionAssert.AreEqual(
            new[] { "log:test", "Decision", "Deny", "None", "True", entry.GetCanonicalEncodedSize().ToString(CultureInfo.InvariantCulture) },
            captured.Fields.Select(field => Text(captured[field])).ToArray());
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheOutcomeLevel_IsTheDefault()
    {
        CapturingLogger log = new();

        _ = await new LogMirrorAuditWriter(new LogMirrorAuditWriterOptions { LoggerFactory = log }).WriteAsync(CanaryEvent(), CancellationToken.None);

        CollectionAssert.AreEqual(OutcomeFields, Assert.ContainsSingle(log.Entries).Fields);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheKeysLevel_AddsExactlyTheScopeAndTheIdentifiers_AndNoContent()
    {
        Web3AuditEvent entry = CanaryEvent();

        CapturedEntry captured = await OneEntryAsync(LogMirrorContent.Keys, entry);

        CollectionAssert.AreEqual(KeyFields, captured.Fields);
        CollectionAssert.AreEqual(
            new[] { KeyCanaries[0], KeyCanaries[2], KeyCanaries[3], CanaryOrdinal.ToString(CultureInfo.InvariantCulture), KeyCanaries[4], KeyCanaries[1], KeyCanaries[5] },
            KeyFields[OutcomeFields.Length..].Select(field => Text(captured[field])).ToArray());
        string everything = captured.Everything();
        foreach (string canary in ContentCanaries)
        {
            Assert.DoesNotContain(canary, everything, StringComparison.OrdinalIgnoreCase);
        }

        Assert.DoesNotContain(entry.ContentFingerprint.ToString("x16", CultureInfo.InvariantCulture), everything);
        Assert.DoesNotContain("\"eventId\"", everything, "no record text");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheFullLevel_AddsExactlyTheCodesReferencesFingerprintAndRecord()
    {
        Web3AuditEvent entry = CanaryEvent();

        CapturedEntry captured = await OneEntryAsync(LogMirrorContent.Full, entry);

        CollectionAssert.AreEqual(FullFields, captured.Fields);
        CollectionAssert.AreEqual(
            new[]
            {
                ContentCanaries[6], ContentCanaries[7], ContentCanaries[8] + "|" + ContentCanaries[9], ContentCanaries[0], ContentCanaries[1], ContentCanaries[2],
                ContentCanaries[3], ContentCanaries[4], ContentCanaries[5], entry.ContentFingerprint.ToString("x16", CultureInfo.InvariantCulture), ReferenceEncoder.Encode(entry),
            },
            FullFields[KeyFields.Length..].Select(field => Text(captured[field])).ToArray());

        // The message prints the items of a list, not the name of its type.
        Assert.Contains($"evidence [{ContentCanaries[8]}, {ContentCanaries[9]}], request", captured.Message);
        Assert.Contains($"findings [{ContentCanaries[6]}], gaps [{ContentCanaries[7]}],", captured.Message);
        Assert.DoesNotContain("System.", captured.Message);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AListFieldOfTheFullLevel_IsAListWhoseTextIsItsItems_NotATypeName()
    {
        // .NET's JSON console formatter, among others, writes a value that is not a primitive with ToString().
        Web3AuditEvent entry = (EventSpec.Decision() with
        {
            FindingCodes = ["FIRST_FINDING", "SECOND_FINDING"],
            GapCodes = [],
            EvidenceReferences = ["evidence:1", "evidence:2"],
        }).Build();

        CapturedEntry captured = await OneEntryAsync(LogMirrorContent.Full, entry);

        Assert.AreEqual("FIRST_FINDING, SECOND_FINDING", captured["FindingCodes"]!.ToString());
        Assert.AreEqual(string.Empty, captured["GapCodes"]!.ToString());
        Assert.AreEqual("evidence:1, evidence:2", captured["EvidenceReferences"]!.ToString());

        // A sink that reads the value as a list still gets the items.
        IReadOnlyList<string> findings = Assert.IsInstanceOfType<IReadOnlyList<string>>(captured["FindingCodes"]);
        Assert.HasCount(2, findings);
        Assert.AreEqual("SECOND_FINDING", findings[1]);
        CollectionAssert.AreEqual(new[] { "FIRST_FINDING", "SECOND_FINDING" }, findings.ToArray());
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheFullLevel_HandsOverTheWholeRecordOfTheLargestEvents()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        foreach (EventSpec spec in new[] { MaximalEvents.Spec(), MaximalEvents.VerificationSpec(), MaximalEvents.OutcomeSpec() })
        {
            Web3AuditEvent entry = spec.Build();

            CapturedEntry captured = await OneEntryAsync(LogMirrorContent.Full, entry);

            Assert.AreEqual(ReferenceEncoder.Encode(entry), (string)captured["CanonicalRecord"]!);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task AnEventWithNothingOptional_AndAnOutcome_CarryTheirAbsentAndObservedValues()
    {
        Web3AuditEvent smallest = EventSpec.Smallest().Build();
        Web3AuditEvent outcome = EventSpec.Outcome().Build();

        CapturedEntry absent = await OneEntryAsync(LogMirrorContent.Full, smallest);
        CapturedEntry observed = await OneEntryAsync(LogMirrorContent.Outcome, outcome);

        Assert.IsNull(absent["ParentEventId"]);
        Assert.IsNull(absent["RequestReference"]);
        Assert.IsEmpty((IEnumerable<string>)absent["FindingCodes"]!);
        Assert.AreEqual(AuditObservedOutcome.Succeeded, observed["ObservedOutcome"]);
        Assert.AreEqual(Web3AuditEventKind.Outcome, observed["Kind"]);
        Assert.IsFalse((bool)observed["ActionWithheld"]!);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task EveryMessageTemplate_IsAConstant_SoNoValueIsInterpolatedIntoIt()
    {
        foreach (LogMirrorContent content in Enum.GetValues<LogMirrorContent>())
        {
            CapturedEntry one = await OneEntryAsync(content, CanaryEvent());
            CapturedEntry other = await OneEntryAsync(content, EventSpec.Smallest().Build());

            Assert.AreEqual(one.Template, other.Template, content.ToString());
            Assert.DoesNotContain(Canary, one.Template, StringComparison.OrdinalIgnoreCase);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheBattery_ReachesAcceptedForEveryWriteThatIsNotCancelled()
    {
        WriterUnderTest mirror = AuditWriterRegistry.All.Single(e => e.ImplementerType == typeof(LogMirrorAuditWriter));
        using WriterFixture fixture = mirror.Create();

        IReadOnlyList<BatteryStep> steps = await OutcomeBattery.RunAsync(fixture.Writer);

        CollectionAssert.AreEqual(
            new[]
            {
                AuditReceiptReason.Retained, AuditReceiptReason.Retained, AuditReceiptReason.Retained, AuditReceiptReason.Retained,
                AuditReceiptReason.Retained, AuditReceiptReason.Retained, AuditReceiptReason.Retained, AuditReceiptReason.Cancelled,
                AuditReceiptReason.Cancelled, AuditReceiptReason.Retained,
            },
            steps.Select(s => s.Receipt.Reason).ToArray());
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ConcurrentWrites_EachGetTheirOwnReceipt_AndEachIsLoggedOnce()
    {
        CapturingLogger log = new();
        LogMirrorAuditWriter writer = Mirror(log, LogMirrorContent.Keys);
        Web3AuditEvent[] events = [.. Enumerable.Range(0, 200).Select(n => TestEvents.Numbered(n))];

        AuditReceipt[] receipts = await Task.WhenAll(events.Select(entry => Task.Run(() => writer.WriteAsync(entry, CancellationToken.None).AsTask())));

        for (int i = 0; i < events.Length; i++)
        {
            Assert.IsTrue(receipts[i].Status == AuditReceiptStatus.Accepted && receipts[i].IsBoundTo(writer.WriterId, events[i]), events[i].EventId);
        }

        CollectionAssert.AreEquivalent(events.Select(e => e.EventId).ToArray(), log.Entries.Select(e => (string)e["AuditEventId"]!).ToArray());
    }

    [TestMethod]
    [Timeout(60_000)]
    public void AWrite_AllocatesItsReceiptAndNothingElse_WhenTheLevelIsDisabled_AndAtTheOutcomeAndKeysLevels()
    {
        Web3AuditEvent entry = TestEvents.Decision("evt-1");
        _ = entry.ContentFingerprint;
        DiscardingLogger enabled = new();
        List<(string Name, LogMirrorAuditWriter Writer)> cases =
        [
            ("Outcome, enabled", Mirror(enabled, LogMirrorContent.Outcome, "log:allocation")),
            ("Keys, enabled", Mirror(enabled, LogMirrorContent.Keys, "log:allocation")),
            .. Enum.GetValues<LogMirrorContent>().Select(content => ($"{content}, disabled", Mirror(new DiscardingLogger(enabled: false), content, "log:allocation"))),
            ("Full, NullLogger", Mirror(NullLoggerFactory.Instance, LogMirrorContent.Full, "log:allocation")),
        ];
        Action<int> receipt = _ => GC.KeepAlive(AuditReceipt.ForValidated(AuditReceiptStatus.Accepted, AuditReceiptReason.Retained, "log:allocation", entry));
        long receiptBytes = Allocations.SmallestBatch(receipt);
        Assert.AreNotEqual(0L, receiptBytes, "the receipt is an object, so the measurement sees allocations");

        foreach ((string name, LogMirrorAuditWriter writer) in cases)
        {
            long bytes = Allocations.SmallestBatch(_ => GC.KeepAlive(writer.WriteAsync(entry, CancellationToken.None).ResultBlocking()));

            Assert.AreEqual(receiptBytes, bytes, name);
        }

        Assert.IsGreaterThan(0L, enabled.Entries, "the enabled cases did reach the logger");
    }
}
