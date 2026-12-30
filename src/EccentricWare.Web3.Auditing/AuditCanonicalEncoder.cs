using System.Text;

namespace EccentricWare.Web3.Auditing;

/// <summary>
/// Writes the canonical record of an event as UTF-8 bytes: the exact bytes that <see cref="AuditEncodedSize.Measure"/> counts and
/// fingerprints, because both are sinks of <see cref="AuditEncodedSize.Walk"/>. So the byte count equals
/// <see cref="Web3AuditEvent.GetCanonicalEncodedSize"/> and the FNV-1a hash of the bytes equals
/// <see cref="Web3AuditEvent.ContentFingerprint"/>. Nothing is escaped: validation guarantees that no value contains a quote, a
/// backslash or a control character. Nothing is allocated: the record goes straight into the caller's span.
/// </summary>
internal static class AuditCanonicalEncoder
{
    /// <summary>Writes the canonical record of <paramref name="entry"/> to the start of <paramref name="destination"/>.</summary>
    /// <param name="entry">The event.</param>
    /// <param name="destination">At least <see cref="Web3AuditEvent.GetCanonicalEncodedSize"/> bytes. Nothing is written when it is shorter.</param>
    /// <returns>The number of bytes written, which equals <see cref="Web3AuditEvent.GetCanonicalEncodedSize"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is shorter than the canonical size.</exception>
    internal static int Write(Web3AuditEvent entry, Span<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (destination.Length < entry.GetCanonicalEncodedSize())
        {
            throw new ArgumentException("The destination is shorter than the canonical encoded size.", nameof(destination));
        }

        Cursor c = new(destination);
        AuditEncodedSize.Walk(entry, ref c);

        return c.Position;
    }

    // A write position over the caller's span. Every slice is bounds-checked by the span, so a mistake in the walker or here
    // throws instead of writing outside the destination.
    private ref struct Cursor(Span<byte> buffer) : IAuditRecordSink
    {
        private readonly Span<byte> _buffer = buffer;

        internal int Position { get; private set; }

        public void Raw(scoped ReadOnlySpan<byte> bytes)
        {
            bytes.CopyTo(_buffer[Position..]);
            Position += bytes.Length;
        }

        public void Value(string value) => Position += Encoding.UTF8.GetBytes(value, _buffer[Position..]);
    }
}
