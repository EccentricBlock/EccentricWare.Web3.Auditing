namespace EccentricWare.Web3.Auditing;

/// <summary>The result of comparing an observed request with an independent expectation.</summary>
public enum AuditComparison
{
    /// <summary>No comparison recorded.</summary>
    None = 0,

    /// <summary>Every comparable field matched.</summary>
    Match = 1,

    /// <summary>A trusted comparable field differed.</summary>
    Mismatch = 2,

    /// <summary>No expectation was requested or supplied.</summary>
    NotRequested = 3,

    /// <summary>An expectation was supplied but the evidence needed to compare it was missing or truncated.</summary>
    Incomplete = 4,
}
