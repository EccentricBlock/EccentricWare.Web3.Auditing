using System.Collections.Immutable;

namespace EccentricWare.Web3.Auditing.EntityFrameworkCore;

/// <summary>
/// Validated events read by <see cref="EfAuditReader{TContext}"/>, in the query's order. Each was rebuilt from its stored record
/// through the constructor of <see cref="Web3AuditEvent"/>, its record is canonical and every column agrees with it. That detects
/// damage, not tampering: whoever can update a row can write a consistent one. It is not a receipt.
/// </summary>
public sealed class AuditEventPage : IAuditReadOutcome
{
    internal AuditEventPage(AuditReadStatus status, ImmutableArray<Web3AuditEvent> events, string? nextCursor)
    {
        Status = status;
        Events = events;
        NextCursor = nextCursor;
    }

    /// <summary>How the read ended. Check it before reading <see cref="Events"/>: a failed read has none.</summary>
    public AuditReadStatus Status { get; }

    /// <summary>The events. Empty unless <see cref="Status"/> is <see cref="AuditReadStatus.Success"/>; never <c>default</c>.</summary>
    public ImmutableArray<Web3AuditEvent> Events { get; }

    /// <summary>Whether more rows matched than the page holds.</summary>
    public bool HasMore => NextCursor is not null;

    /// <summary>The cursor for the next page, or <see langword="null"/> when <see cref="HasMore"/> is <see langword="false"/>.</summary>
    public string? NextCursor { get; }

    internal static AuditEventPage Refused(AuditReadStatus status) => new(status, [], null);
}
