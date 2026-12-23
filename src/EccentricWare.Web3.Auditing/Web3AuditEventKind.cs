namespace EccentricWare.Web3.Auditing;

/// <summary>The role an audit event plays in a verification or dispatch workflow.</summary>
public enum Web3AuditEventKind
{
    /// <summary>Not a valid kind. A default value is rejected.</summary>
    None = 0,

    /// <summary>A standalone verification result: comparison, findings and gaps, with no policy decision.</summary>
    Verification = 1,

    /// <summary>A policy decision, including a decision whose action the host withheld.</summary>
    Decision = 2,

    /// <summary>The independently observed outcome of a planned action, linked to its decision by <see cref="Web3AuditEvent.ParentEventId"/>.</summary>
    Outcome = 3,
}
