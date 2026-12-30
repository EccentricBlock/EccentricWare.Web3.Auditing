using System.Collections.Immutable;

namespace EccentricWare.Web3.Auditing.EntityFrameworkCore;

/// <summary>
/// Validated events read by <see cref="EfAuditReader{TContext}"/>, in the query's order. Each was rebuilt from its stored record
/// through the constructor of <see cref="Web3AuditEvent"/>, its record is canonical and every column agrees with it. That detects
/// damage, not tampering: whoever can update a row can write a consistent one. It is not a receipt.
/// </summary>
/// <remarks>
/// <b>Check <see cref="Status"/> first.</b> A refused read, one with any status but <see cref="AuditReadStatus.Success"/>, returns a
/// page that says nothing about what is stored: <see cref="Events"/>, <see cref="HasMore"/> and <see cref="NextCursor"/> throw
/// <see cref="InvalidOperationException"/>, so that it cannot be taken for an empty result. A serialiser or a logger that reads every
/// property of a refused page meets that exception too.
/// </remarks>
public sealed class AuditEventPage : IAuditReadOutcome
{
    private readonly ImmutableArray<Web3AuditEvent> _events;
    private readonly string? _nextCursor;

    internal AuditEventPage(AuditReadStatus status, ImmutableArray<Web3AuditEvent> events, string? nextCursor)
    {
        Status = status;
        _events = events;
        _nextCursor = nextCursor;
    }

    /// <summary>How the read ended. Check it before anything else: the other members of a refused page throw.</summary>
    public AuditReadStatus Status { get; }

    /// <summary>The events, empty when no row matched; never <c>default</c>.</summary>
    /// <exception cref="InvalidOperationException">The read was refused: <see cref="Status"/> is not <see cref="AuditReadStatus.Success"/>.</exception>
    public ImmutableArray<Web3AuditEvent> Events
    {
        get
        {
            AuditReadRefusal.ThrowIfRefused(Status);
            return _events;
        }
    }

    /// <summary>Whether more rows matched than the page holds.</summary>
    /// <exception cref="InvalidOperationException">The read was refused: <see cref="Status"/> is not <see cref="AuditReadStatus.Success"/>.</exception>
    public bool HasMore => NextCursor is not null;

    /// <summary>The cursor for the next page, or <see langword="null"/> when <see cref="HasMore"/> is <see langword="false"/>.</summary>
    /// <exception cref="InvalidOperationException">The read was refused: <see cref="Status"/> is not <see cref="AuditReadStatus.Success"/>.</exception>
    public string? NextCursor
    {
        get
        {
            AuditReadRefusal.ThrowIfRefused(Status);
            return _nextCursor;
        }
    }

    internal static AuditEventPage Refused(AuditReadStatus status) => new(status, [], null);
}
