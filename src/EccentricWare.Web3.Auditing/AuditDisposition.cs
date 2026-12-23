namespace EccentricWare.Web3.Auditing;

/// <summary>The policy decision recorded for a request. A disposition never grants authority to execute.</summary>
public enum AuditDisposition
{
    /// <summary>No decision recorded.</summary>
    None = 0,

    /// <summary>Policy permitted the action.</summary>
    Allow = 1,

    /// <summary>Policy refused the action, or a trusted comparable field mismatched.</summary>
    Deny = 2,

    /// <summary>Policy asked for human review.</summary>
    Review = 3,

    /// <summary>Evidence was missing, incomplete or conflicting, so no decision could be made.</summary>
    Unknown = 4,

    /// <summary>No policy was evaluated.</summary>
    NotRun = 5,
}
