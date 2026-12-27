using Microsoft.Extensions.Logging;

namespace EccentricWare.Web3.Auditing;

/// <summary>
/// Settings for a <see cref="LogMirrorAuditWriter"/>. Only <see cref="LoggerFactory"/> is required. The writer reads and validates
/// the options when it is created, so later changes to an instance have no effect.
/// </summary>
public sealed class LogMirrorAuditWriterOptions
{
    /// <summary>
    /// The factory the writer creates its one logger from, under the category <see cref="LogMirrorAuditWriter.CategoryName"/>.
    /// Required. The writer takes a factory rather than a logger so that the category is always that one, and a host can give the
    /// mirrored events their own sink and retention by it. The host keeps the factory and disposes it.
    /// </summary>
    public required ILoggerFactory LoggerFactory { get; init; }

    /// <summary>How much of each event is copied into the log. The default is <see cref="LogMirrorContent.Outcome"/>.</summary>
    public LogMirrorContent Content { get; init; } = LogMirrorContent.Outcome;

    /// <summary>
    /// The writer identity stamped on receipts, validated like an event identifier. <see langword="null"/> generates <c>log:</c>
    /// plus a new GUID for each writer instance. Never give it the identity of the authoritative writer: receipts of two writers
    /// with one identity bind each other's events.
    /// </summary>
    public string? WriterId { get; init; }
}
