using System.Diagnostics.CodeAnalysis;

namespace EccentricWare.Web3.Auditing.EntityFrameworkCore;

/// <summary>
/// How a read by <see cref="EfAuditReader{TContext}"/> ended. Only <see cref="Success"/> returns rows or events: every other value
/// returns a refused page, which says nothing about what is stored, and whose members that describe results throw
/// <see cref="InvalidOperationException"/>. A status is never a receipt.
/// </summary>
public enum AuditReadStatus
{
    /// <summary>No outcome. No read returns it.</summary>
    Unspecified = 0,

    /// <summary>The read ran. A page with nothing in it means that no row matched.</summary>
    Success = 1,

    /// <summary>The reader's admission limit was reached. No context was created.</summary>
    Saturated = 2,

    /// <summary>The read's own timeout expired.</summary>
    Timeout = 3,

    /// <summary>The caller's token was cancelled.</summary>
    Cancelled = 4,

    /// <summary>
    /// The cursor is not a well-formed cursor for this kind of query. A cursor is not signed, so one that was changed and is still
    /// well formed is accepted, and selects another position in the call's scope.
    /// </summary>
    InvalidCursor = 5,

    /// <summary>A stored row is not one this version of the package writes. Nothing of the page is returned.</summary>
    CorruptRecord = 6,

    /// <summary>A stored row names a later schema version. It was not interpreted.</summary>
    UnsupportedSchemaVersion = 7,

    /// <summary>The database returned a row that does not match the request exactly, for example through a case-insensitive column. Nothing of the page is returned.</summary>
    IntegrityViolation = 8,

    /// <summary>The factory, the context's first use (the host's <c>OnConfiguring</c> and <c>OnModelCreating</c>), the connection or the query failed.</summary>
    StorageUnavailable = 9,
}

// What both page types say of a read, for the log.
internal interface IAuditReadOutcome
{
    AuditReadStatus Status { get; }
}

// A refused page must not answer for results it does not have: "no rows" and "no more" would read as what the table holds. The
// message names the status and nothing of the request.
internal static class AuditReadRefusal
{
    internal static void ThrowIfRefused(AuditReadStatus status)
    {
        if (status != AuditReadStatus.Success)
        {
            Throw(status);
        }
    }

    [DoesNotReturn]
    private static void Throw(AuditReadStatus status) =>
        throw new InvalidOperationException($"The audit read was refused with status {status}, so the page has no results to read. Check Status before reading anything else.");
}
