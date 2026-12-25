namespace EccentricWare.Web3.Auditing;

/// <summary>
/// Compares events by their audit key, the scope and the event ID, ordinally. Content is compared separately, with
/// <see cref="Web3AuditEvent.Equals(Web3AuditEvent?)"/>. The writers that remember keys (memory and JSONL) share it, so the key rule
/// is in one place.
/// </summary>
internal sealed class AuditEventKeyComparer : IEqualityComparer<Web3AuditEvent>
{
    internal static readonly AuditEventKeyComparer Instance = new();

    public bool Equals(Web3AuditEvent? x, Web3AuditEvent? y)
    {
        if (ReferenceEquals(x, y))
        {
            return true;
        }

        return x is not null
            && y is not null
            && string.Equals(x.EventId, y.EventId, StringComparison.Ordinal)
            && string.Equals(x.Scope, y.Scope, StringComparison.Ordinal);
    }

    public int GetHashCode(Web3AuditEvent obj) => HashCode.Combine(obj.Scope, obj.EventId);
}
