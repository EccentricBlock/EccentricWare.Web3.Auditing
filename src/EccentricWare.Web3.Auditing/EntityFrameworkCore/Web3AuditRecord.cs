using System.Globalization;
using System.Text;

namespace EccentricWare.Web3.Auditing.EntityFrameworkCore;

/// <summary>
/// One audit event as a row of the table <c>web3_audit_events</c>. The columns repeat the identity, the time and the common filters
/// as portable scalars, and <see cref="Record"/> holds the canonical record, exactly the text a JSONL line would carry. The
/// primary key is (<see cref="Scope"/>, <see cref="EventId"/>). <see cref="Web3AuditModelBuilderExtensions.AddWeb3Auditing"/> maps it.
/// </summary>
/// <remarks>
/// The row is written by <see cref="Web3AuditDbContextExtensions.StageWeb3Audit"/> and by <see cref="EfAuditWriter{TContext}"/>, never
/// by hand: a hand-built row can disagree with its own <see cref="Record"/>. The documentation page for the EF Core writer lists the
/// columns, types and lengths. <see cref="Web3AuditMigrationBuilderExtensions.CreateWeb3AuditTable"/> creates the table in a host's
/// migration on SQLite or PostgreSQL.
/// </remarks>
public sealed class Web3AuditRecord
{
    /// <summary>The trusted scope of the event. Column <c>scope</c>, text of at most 64 characters, part of the primary key.</summary>
    public required string Scope { get; init; }

    /// <summary>The event ID. Column <c>event_id</c>, text of at most 64 characters, part of the primary key.</summary>
    public required string EventId { get; init; }

    /// <summary>The producing component. Column <c>producer</c>, text of at most 64 characters.</summary>
    public required string Producer { get; init; }

    /// <summary>The operation the event belongs to. Column <c>operation_id</c>, text of at most 64 characters, first in the reconstruction index after the scope.</summary>
    public required string OperationId { get; init; }

    /// <summary>The zero-based item within the operation. Column <c>item_ordinal</c>, integer.</summary>
    public int ItemOrdinal { get; init; }

    /// <summary>The attempt of the operation. Column <c>attempt_id</c>, text of at most 64 characters.</summary>
    public required string AttemptId { get; init; }

    /// <summary>The canonical kind name: <c>verification</c>, <c>decision</c> or <c>outcome</c>. Column <c>kind</c>, text.</summary>
    public required string Kind { get; init; }

    /// <summary>When the host observed the fact, in UTC epoch milliseconds. Column <c>observed_at_ms</c>, 64-bit integer.</summary>
    public long ObservedAtUnixMilliseconds { get; init; }

    /// <summary>The parent event in the same scope, or <see langword="null"/>. Column <c>parent_event_id</c>, nullable text of at most 64 characters.</summary>
    public string? ParentEventId { get; init; }

    /// <summary>The canonical disposition name (<c>allow</c>, <c>deny</c>, <c>review</c>, <c>unknown</c>, <c>notRun</c>), or <see langword="null"/> when the event has none. Column <c>disposition</c>, nullable text.</summary>
    public string? Disposition { get; init; }

    /// <summary>The canonical observed-outcome name (<c>notDispatched</c>, <c>succeeded</c>, <c>failed</c>, <c>unknown</c>), or <see langword="null"/> when the event has none. Column <c>outcome</c>, nullable text.</summary>
    public string? Outcome { get; init; }

    /// <summary>Whether the host withheld the action. Column <c>action_withheld</c>, boolean.</summary>
    public bool ActionWithheld { get; init; }

    /// <summary>The content fingerprint as 16 lower-case hexadecimal characters. Column <c>content_fingerprint</c>, fixed-width text. A guard against mix-ups, never proof of identical content: compare <see cref="Record"/>.</summary>
    public required string ContentFingerprint { get; init; }

    /// <summary>The schema version of the canonical record (<see cref="Web3AuditEvent.CurrentSchemaVersion"/> when written). Column <c>schema_version</c>, integer.</summary>
    public int SchemaVersion { get; init; }

    /// <summary>The canonical record text, exactly as the encoder produces it. Column <c>record</c>, unbounded text. This is what identity is decided on.</summary>
    public required string Record { get; init; }

    // Builds the row for an event. The names come from the encoder's own tables (without their quotes), so the columns and the record
    // cannot disagree about a name.
    internal static Web3AuditRecord From(Web3AuditEvent entry)
    {
        byte[] bytes = new byte[entry.GetCanonicalEncodedSize()];
        int written = AuditCanonicalEncoder.Write(entry, bytes);
        return new Web3AuditRecord
        {
            Scope = entry.Scope,
            EventId = entry.EventId,
            Producer = entry.Producer,
            OperationId = entry.OperationId,
            ItemOrdinal = entry.ItemOrdinal,
            AttemptId = entry.AttemptId,
            Kind = Unquoted(AuditEncodedSize.KindName(entry.Kind)),
            ObservedAtUnixMilliseconds = entry.ObservedAtUnixMilliseconds,
            ParentEventId = entry.ParentEventId,
            Disposition = entry.Disposition == AuditDisposition.None ? null : Unquoted(AuditEncodedSize.DispositionName(entry.Disposition)),
            Outcome = entry.ObservedOutcome == AuditObservedOutcome.None ? null : Unquoted(AuditEncodedSize.OutcomeName(entry.ObservedOutcome)),
            ActionWithheld = entry.ActionWithheld,
            ContentFingerprint = entry.ContentFingerprint.ToString("x16", CultureInfo.InvariantCulture),
            SchemaVersion = Web3AuditEvent.CurrentSchemaVersion,
            Record = Encoding.UTF8.GetString(bytes, 0, written),
        };
    }

    private static string Unquoted(ReadOnlySpan<byte> quoted) => Encoding.UTF8.GetString(quoted[1..^1]);
}
