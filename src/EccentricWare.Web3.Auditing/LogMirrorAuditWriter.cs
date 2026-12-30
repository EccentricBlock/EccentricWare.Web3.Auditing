using System.Collections;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace EccentricWare.Web3.Auditing;

/// <summary>
/// Mirrors each audit event to <see cref="ILogger"/> as one structured entry at <see cref="LogLevel.Information"/>, under the
/// category <see cref="CategoryName"/>. It is a copy for diagnostics, beside the writer that holds the evidence, never in its place.
/// </summary>
/// <remarks>
/// <para>
/// It reports <see cref="AuditWriterDurability.Volatile"/> and <b>never returns</b> <see cref="AuditReceiptStatus.Committed"/>, so
/// its receipt never satisfies <see cref="AuditReceipt.IsCommittedFor"/> and never opens a gate that requires durable evidence.
/// <b><see cref="AuditReceiptStatus.Accepted"/> means only that the logger call returned</b>: the event was handed to the logging
/// pipeline, which may filter, sample, buffer or drop it without the writer seeing that. It is not proof that anything is stored.
/// </para>
/// <para>
/// <b>It keeps no key set.</b> The same event again, or different content under the same scope and event ID, is logged again and
/// answered <see cref="AuditReceiptStatus.Accepted"/> / <see cref="AuditReceiptReason.Retained"/>: it never returns
/// <see cref="AuditReceiptReason.DuplicateRetry"/> or <see cref="AuditReceiptReason.Conflict"/>. It has no size limit of its own
/// and no admission limit, so it never returns <see cref="AuditReceiptReason.EventTooLarge"/> or
/// <see cref="AuditReceiptReason.Saturated"/>.
/// </para>
/// <para>
/// A write is synchronous: the logger runs on the caller's thread and the returned value task is already complete. A provider that
/// blocks, blocks the caller. There is no queue, timer or thread of the writer's own, and no log scope is opened. A logger that
/// throws gives an UNKNOWN receipt and is counted (<see cref="LoggingFailures"/>).
/// </para>
/// <para>
/// What an entry holds is fixed by <see cref="LogMirrorContent"/>. The message templates are constants and every value is a
/// structured argument. The identifiers were validated when the event was built, which is a typo guard and not a security control.
/// </para>
/// </remarks>
public sealed partial class LogMirrorAuditWriter : IAuditWriter
{
    /// <summary>The category of the writer's logger: <c>EccentricWare.Web3.Auditing.Mirror</c>.</summary>
    public const string CategoryName = "EccentricWare.Web3.Auditing.Mirror";

    private readonly ILogger _logger;
    private readonly LogMirrorContent _content;
    private long _loggingFailures;

    /// <summary>Creates a writer and its logger. The options are validated and copied.</summary>
    /// <param name="options">The logger factory, content level and identity.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> or its <see cref="LogMirrorAuditWriterOptions.LoggerFactory"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="LogMirrorAuditWriterOptions.Content"/> is not a defined value.</exception>
    /// <exception cref="ArgumentException"><see cref="LogMirrorAuditWriterOptions.WriterId"/> violates the identifier allowlist.</exception>
    public LogMirrorAuditWriter(LogMirrorAuditWriterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        // Read each option once: the values are validated and used from these locals.
        ILoggerFactory factory = options.LoggerFactory;
        LogMirrorContent content = options.Content;
        string? writerId = options.WriterId;
        ArgumentNullException.ThrowIfNull(factory, nameof(options.LoggerFactory));
        // The values are 0 to 2, so as an unsigned number every undefined one is above the last.
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)content, (uint)LogMirrorContent.Full, nameof(options.Content));

        WriterId = writerId is null
            ? string.Concat("log:", Guid.NewGuid().ToString("N"))
            : AuditFieldRules.RequiredIdentifier(writerId, nameof(options.WriterId));
        _content = content;
        _logger = factory.CreateLogger(CategoryName);
    }

    /// <summary>
    /// The identity stamped on every receipt this writer issues. It also implements <see cref="IAuditWriter.WriterId"/>, so a host
    /// that holds the writer as an <see cref="IAuditWriter"/> reads the same value.
    /// </summary>
    public string WriterId { get; }

    /// <summary>
    /// Always <see cref="AuditWriterDurability.Volatile"/>: the event is handed to a logging pipeline whose persistence the writer
    /// cannot see. This implements <see cref="IAuditWriter.Durability"/>. The writer never returns
    /// <see cref="AuditReceiptStatus.Committed"/>.
    /// </summary>
    public AuditWriterDurability Durability => AuditWriterDurability.Volatile;

    /// <summary>
    /// The writes in which the logger or a provider threw, since this writer was created. Each was answered
    /// <see cref="AuditReceiptStatus.Unknown"/>, so the entry may be missing from the log. The writer logs nothing about them, so
    /// this count and those receipts are how a host finds a failing sink. It does not count an entry that the pipeline filtered,
    /// sampled or dropped without throwing, nor a write refused because <see cref="LogLevel.Information"/> is not enabled. The
    /// count belongs to this instance, only grows, and may be read from any thread.
    /// </summary>
    public long LoggingFailures => Interlocked.Read(ref _loggingFailures);

    /// <summary>
    /// Hands the event to the logger and returns one receipt. The call is synchronous and returns a completed
    /// <see cref="ValueTask{TResult}"/>.
    /// </summary>
    /// <param name="entry">The immutable event to mirror.</param>
    /// <param name="cancellationToken">A token honoured before the logger is called. An entry cannot be taken back once it is handed over.</param>
    /// <returns>
    /// A receipt bound to this writer and the exact event: <see cref="AuditReceiptStatus.Accepted"/> /
    /// <see cref="AuditReceiptReason.Retained"/> when the logger call returned; <see cref="AuditReceiptStatus.Failed"/> /
    /// <see cref="AuditReceiptReason.Cancelled"/> for an already cancelled token; <see cref="AuditReceiptStatus.Failed"/> /
    /// <see cref="AuditReceiptReason.StorageUnavailable"/> when <see cref="LogLevel.Information"/> is not enabled for the
    /// category, so nothing was emitted; <see cref="AuditReceiptStatus.Unknown"/> / <see cref="AuditReceiptReason.None"/> when the
    /// logger or a provider threw, because it may have emitted. An exception from the logger never escapes. Never
    /// <see cref="AuditReceiptStatus.Committed"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> is <see langword="null"/>.</exception>
    public ValueTask<AuditReceipt> WriteAsync(Web3AuditEvent entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (cancellationToken.IsCancellationRequested)
        {
            return Receipt(AuditReceiptStatus.Failed, AuditReceiptReason.Cancelled, entry);
        }

        try
        {
            if (!_logger.IsEnabled(LogLevel.Information))
            {
                return Receipt(AuditReceiptStatus.Failed, AuditReceiptReason.StorageUnavailable, entry);
            }

            Emit(entry);
        }
#pragma warning disable CA1031 // The logger is the host's code: whatever it throws, the answer is that the entry may or may not have been emitted.
        catch (Exception)
#pragma warning restore CA1031
        {
            Interlocked.Increment(ref _loggingFailures);
            return Receipt(AuditReceiptStatus.Unknown, AuditReceiptReason.None, entry);
        }

        return Receipt(AuditReceiptStatus.Accepted, AuditReceiptReason.Retained, entry);
    }

    private ValueTask<AuditReceipt> Receipt(AuditReceiptStatus status, AuditReceiptReason reason, Web3AuditEvent entry) =>
        ValueTask.FromResult(AuditReceipt.ForValidated(status, reason, WriterId, entry));

    // The level was checked by the caller, so the messages skip their own check.
    [SuppressMessage("Performance", "CA1873", Justification = "The only caller has checked that the level is enabled.")]
    private void Emit(Web3AuditEvent entry)
    {
        int size = entry.GetCanonicalEncodedSize();
        switch (_content)
        {
            case LogMirrorContent.Outcome:
                Messages.Outcome(_logger, WriterId, entry.Kind, entry.Disposition, entry.ObservedOutcome, entry.ActionWithheld, size);
                break;

            case LogMirrorContent.Keys:
                Messages.Keys(
                    _logger, WriterId, entry.Kind, entry.Disposition, entry.ObservedOutcome, entry.ActionWithheld, size,
                    entry.Scope, entry.EventId, entry.OperationId, entry.ItemOrdinal, entry.AttemptId, entry.Producer, entry.ParentEventId);
                break;

            default:
                Messages.Full(
                    _logger, WriterId, entry.Kind, entry.Disposition, entry.ObservedOutcome, entry.ActionWithheld, size,
                    entry.Scope, entry.EventId, entry.OperationId, entry.ItemOrdinal, entry.AttemptId, entry.Producer, entry.ParentEventId,
                    new LoggedList(entry.FindingCodes), new LoggedList(entry.GapCodes), new LoggedList(entry.EvidenceReferences),
                    entry.RequestReference, entry.ExpectationReference,
                    entry.PolicyReference, entry.FactsReference, entry.EngineReference, entry.PackReference,
                    entry.ContentFingerprint.ToString("x16", CultureInfo.InvariantCulture), RecordText(entry, size));
                break;
        }
    }

    private static string RecordText(Web3AuditEvent entry, int size)
    {
        byte[] record = new byte[size];
        return Encoding.UTF8.GetString(record, 0, AuditCanonicalEncoder.Write(entry, record));
    }

    // A list field of an entry. The generated message prints its items, and so does a formatter that writes a structured value with
    // ToString(), as .NET's JSON console formatter does. An ImmutableArray or an array would give that formatter its type name.
    private sealed class LoggedList(ImmutableArray<string> items) : IReadOnlyList<string>
    {
        public int Count => items.Length;

        public string this[int index] => items[index];

        public IEnumerator<string> GetEnumerator() => ((IEnumerable<string>)items).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString() => string.Join(", ", items);
    }

    // The entries. Each ID and name is a contract with whoever queries the log: never reuse or rename one. The mirror's IDs are
    // 1000 to 1099.
    private static partial class Messages
    {
        [LoggerMessage(
            EventId = 1000,
            EventName = "AuditMirrorOutcome",
            Level = LogLevel.Information,
            SkipEnabledCheck = true,
            Message = "Audit event mirrored by {WriterId}: {Kind}, disposition {Disposition}, observed outcome {ObservedOutcome}, action withheld {ActionWithheld}, {EncodedSize} canonical bytes.")]
        public static partial void Outcome(
            ILogger logger, string writerId, Web3AuditEventKind kind, AuditDisposition disposition, AuditObservedOutcome observedOutcome, bool actionWithheld, int encodedSize);

        [LoggerMessage(
            EventId = 1001,
            EventName = "AuditMirrorKeys",
            Level = LogLevel.Information,
            SkipEnabledCheck = true,
            Message = "Audit event mirrored by {WriterId}: {Kind}, disposition {Disposition}, observed outcome {ObservedOutcome}, action withheld {ActionWithheld}, {EncodedSize} canonical bytes; scope {Scope}, event {AuditEventId}, operation {OperationId}, item {ItemOrdinal}, attempt {AttemptId}, producer {Producer}, parent {ParentEventId}.")]
        public static partial void Keys(
            ILogger logger, string writerId, Web3AuditEventKind kind, AuditDisposition disposition, AuditObservedOutcome observedOutcome, bool actionWithheld, int encodedSize,
            string scope, string auditEventId, string operationId, int itemOrdinal, string attemptId, string producer, string? parentEventId);

        [LoggerMessage(
            EventId = 1002,
            EventName = "AuditMirrorFull",
            Level = LogLevel.Information,
            SkipEnabledCheck = true,
            Message = "Audit event mirrored by {WriterId}: {Kind}, disposition {Disposition}, observed outcome {ObservedOutcome}, action withheld {ActionWithheld}, {EncodedSize} canonical bytes; scope {Scope}, event {AuditEventId}, operation {OperationId}, item {ItemOrdinal}, attempt {AttemptId}, producer {Producer}, parent {ParentEventId}; findings {FindingCodes}, gaps {GapCodes}, evidence {EvidenceReferences}, request {RequestReference}, expectation {ExpectationReference}, policy {PolicyReference}, facts {FactsReference}, engine {EngineReference}, pack {PackReference}, fingerprint {ContentFingerprint}, record {CanonicalRecord}")]
        public static partial void Full(
            ILogger logger, string writerId, Web3AuditEventKind kind, AuditDisposition disposition, AuditObservedOutcome observedOutcome, bool actionWithheld, int encodedSize,
            string scope, string auditEventId, string operationId, int itemOrdinal, string attemptId, string producer, string? parentEventId,
            LoggedList findingCodes, LoggedList gapCodes, LoggedList evidenceReferences,
            string? requestReference, string? expectationReference, string? policyReference, string? factsReference, string? engineReference,
            string? packReference, string contentFingerprint, string canonicalRecord);
    }
}
