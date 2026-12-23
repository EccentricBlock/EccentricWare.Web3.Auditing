namespace EccentricWare.Web3.Auditing;

/// <summary>How an independent expectation (for example an order) relates to a decision.</summary>
public enum AuditExpectationLink
{
    /// <summary>Not recorded.</summary>
    Unspecified = 0,

    /// <summary>An expectation was supplied and linked.</summary>
    Linked = 1,

    /// <summary>A required expectation was missing.</summary>
    Missing = 2,

    /// <summary>An expectation was supplied but was incomplete.</summary>
    SuppliedIncomplete = 3,

    /// <summary>The route makes the expectation optional and none was supplied.</summary>
    OptionalAbsent = 4,
}
