namespace EccentricWare.Web3.Auditing;

/// <summary>What was independently observed after a planned action. Only an <see cref="Web3AuditEventKind.Outcome"/> event carries one.</summary>
public enum AuditObservedOutcome
{
    /// <summary>No outcome recorded.</summary>
    None = 0,

    /// <summary>The action was not dispatched, including a late withholding after a decision.</summary>
    NotDispatched = 1,

    /// <summary>The action was dispatched and the downstream system reported success.</summary>
    Succeeded = 2,

    /// <summary>The action was dispatched and the downstream system reported failure.</summary>
    Failed = 3,

    /// <summary>It is not known whether the action was dispatched or what happened.</summary>
    Unknown = 4,
}
