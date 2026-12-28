namespace EccentricWare.Web3.Auditing;

/// <summary>
/// How much of each event a <see cref="LogMirrorAuditWriter"/> copies into the log. It is fixed when the writer is created. The log
/// pipeline has its own access control and retention, so choose the least that the host needs.
/// </summary>
public enum LogMirrorContent
{
    /// <summary>
    /// What happened and no identity: the writer's ID, the kind, the disposition, the observed outcome, whether the action was
    /// withheld and the canonical encoded size. No scope, identifier, code, reference, fingerprint or record. This is the default.
    /// </summary>
    Outcome = 0,

    /// <summary>
    /// <see cref="Outcome"/>, and what finds the event again: the scope, event ID, operation ID, item ordinal, attempt ID, producer
    /// and parent event ID. It copies the tenant identity into the log pipeline, and identifiers can carry personal data.
    /// </summary>
    Keys = 1,

    /// <summary>
    /// <see cref="Keys"/>, and the event's content: the finding and gap codes, the evidence and other references, the content
    /// fingerprint and the canonical record text. It copies the whole event into the log pipeline.
    /// </summary>
    Full = 2,
}
