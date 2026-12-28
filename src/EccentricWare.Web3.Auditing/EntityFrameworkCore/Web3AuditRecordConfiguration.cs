using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace EccentricWare.Web3.Auditing.EntityFrameworkCore;

// The one mapping of Web3AuditRecord. Portable scalar types only: no HasColumnType, no conversion, no provider-specific annotation.
// Names are explicit so a host's provider migrations do not depend on a naming convention.
internal sealed class Web3AuditRecordConfiguration : IEntityTypeConfiguration<Web3AuditRecord>
{
    internal const string TableName = "web3_audit_events";
    internal const string KeyName = "pk_web3_audit_events";
    internal const string OperationIndexName = "ix_web3_audit_events_scope_operation_item_event";
    internal const string TimeIndexName = "ix_web3_audit_events_scope_observed_event";

    // Identifiers are at most 64 UTF-8 bytes, so never more than 64 characters.
    internal const int IdentifierLength = 64;
    internal const int NameLength = 16;
    internal const int FingerprintLength = 16;

    public void Configure(EntityTypeBuilder<Web3AuditRecord> builder)
    {
        builder.ToTable(TableName);

        // Property names, not anonymous-type expressions: the compiler turns an expression tree with an anonymous type into
        // Expression.New calls that the trimmer cannot analyse (IL2026), and nothing here needs them.
        builder.HasKey(nameof(Web3AuditRecord.Scope), nameof(Web3AuditRecord.EventId)).HasName(KeyName);
        // One index per page order: an operation's events by item, and a scope's events by time. Both end in the event ID, so the
        // order is total. A change here needs the migration helper, the scripts and every host's migration to follow.
        builder.HasIndex(nameof(Web3AuditRecord.Scope), nameof(Web3AuditRecord.OperationId), nameof(Web3AuditRecord.ItemOrdinal), nameof(Web3AuditRecord.EventId)).HasDatabaseName(OperationIndexName);
        builder.HasIndex(nameof(Web3AuditRecord.Scope), nameof(Web3AuditRecord.ObservedAtUnixMilliseconds), nameof(Web3AuditRecord.EventId)).HasDatabaseName(TimeIndexName);

        builder.Property(r => r.Scope).HasColumnName("scope").HasMaxLength(IdentifierLength);
        builder.Property(r => r.EventId).HasColumnName("event_id").HasMaxLength(IdentifierLength);
        builder.Property(r => r.Producer).HasColumnName("producer").HasMaxLength(IdentifierLength);
        builder.Property(r => r.OperationId).HasColumnName("operation_id").HasMaxLength(IdentifierLength);
        builder.Property(r => r.ItemOrdinal).HasColumnName("item_ordinal");
        builder.Property(r => r.AttemptId).HasColumnName("attempt_id").HasMaxLength(IdentifierLength);
        builder.Property(r => r.Kind).HasColumnName("kind").HasMaxLength(NameLength);
        builder.Property(r => r.ObservedAtUnixMilliseconds).HasColumnName("observed_at_ms");
        builder.Property(r => r.ParentEventId).HasColumnName("parent_event_id").HasMaxLength(IdentifierLength);
        builder.Property(r => r.Disposition).HasColumnName("disposition").HasMaxLength(NameLength);
        builder.Property(r => r.Outcome).HasColumnName("outcome").HasMaxLength(NameLength);
        builder.Property(r => r.ActionWithheld).HasColumnName("action_withheld");
        builder.Property(r => r.ContentFingerprint).HasColumnName("content_fingerprint").HasMaxLength(FingerprintLength).IsFixedLength();
        builder.Property(r => r.SchemaVersion).HasColumnName("schema_version");
        builder.Property(r => r.Record).HasColumnName("record");
    }
}
