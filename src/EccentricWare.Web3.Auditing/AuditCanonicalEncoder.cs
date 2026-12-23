using System.Collections.Immutable;
using System.Text;

namespace EccentricWare.Web3.Auditing;

/// <summary>
/// Writes the canonical record of an event as UTF-8 bytes: the exact bytes that <see cref="AuditEncodedSize.Measure"/> counts and
/// fingerprints. It visits the members in the same order, with the same omission rules and the same name tables, so the byte
/// count equals <see cref="Web3AuditEvent.GetCanonicalEncodedSize"/> and the FNV-1a hash of the bytes equals
/// <see cref="Web3AuditEvent.ContentFingerprint"/>. Nothing is escaped: validation guarantees that no value contains a quote, a
/// backslash or a control character. Nothing is allocated: the record goes straight into the caller's span.
/// </summary>
/// <remarks>
/// This is a second implementation of the model in <see cref="AuditEncodedSize"/>. Sharing one walker was not attempted, to avoid
/// risking the size pass that the first-increment measurements cover (the alternative was not benchmarked). The tests hold the two together by comparing both with an independent encoder.
/// </remarks>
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

        c.Raw("{\"v\":"u8);
        c.Number(Web3AuditEvent.CurrentSchemaVersion);
        c.Raw(",\"kind\":"u8);
        c.Raw(AuditEncodedSize.KindName(entry.Kind));
        c.Text(",\"scope\":"u8, entry.Scope);
        c.Text(",\"producer\":"u8, entry.Producer);
        c.Text(",\"eventId\":"u8, entry.EventId);
        c.Text(",\"operationId\":"u8, entry.OperationId);
        c.Raw(",\"item\":"u8);
        c.Number(entry.ItemOrdinal);
        c.Text(",\"attemptId\":"u8, entry.AttemptId);
        c.Raw(",\"observedAt\":"u8);
        c.Number(entry.ObservedAtUnixMilliseconds);

        if (entry.ParentEventId is not null)
        {
            c.Text(",\"parentEventId\":"u8, entry.ParentEventId);
        }

        if (entry.Disposition != AuditDisposition.None)
        {
            c.Raw(",\"disposition\":"u8);
            c.Raw(AuditEncodedSize.DispositionName(entry.Disposition));
        }

        if (entry.Comparison != AuditComparison.None)
        {
            c.Raw(",\"comparison\":"u8);
            c.Raw(AuditEncodedSize.ComparisonName(entry.Comparison));
        }

        if (entry.ActionWithheld)
        {
            c.Raw(",\"withheld\":true"u8);
        }

        if (entry.ObservedOutcome != AuditObservedOutcome.None)
        {
            c.Raw(",\"outcome\":"u8);
            c.Raw(AuditEncodedSize.OutcomeName(entry.ObservedOutcome));
        }

        if (entry.ExpectationLink != AuditExpectationLink.Unspecified)
        {
            c.Raw(",\"expectationLink\":"u8);
            c.Raw(AuditEncodedSize.ExpectationLinkName(entry.ExpectationLink));
        }

        if (entry.RequestReference is not null)
        {
            c.Text(",\"requestRef\":"u8, entry.RequestReference);
        }

        if (entry.ExpectationReference is not null)
        {
            c.Text(",\"expectationRef\":"u8, entry.ExpectationReference);
        }

        if (entry.PolicyReference is not null)
        {
            c.Text(",\"policyRef\":"u8, entry.PolicyReference);
        }

        if (entry.FactsReference is not null)
        {
            c.Text(",\"factsRef\":"u8, entry.FactsReference);
        }

        if (entry.EngineReference is not null)
        {
            c.Text(",\"engineRef\":"u8, entry.EngineReference);
        }

        if (entry.PackReference is not null)
        {
            c.Text(",\"packRef\":"u8, entry.PackReference);
        }

        c.List(",\"findings\":["u8, entry.FindingCodes);
        c.List(",\"gaps\":["u8, entry.GapCodes);
        c.List(",\"evidence\":["u8, entry.EvidenceReferences);
        c.Raw("}"u8);

        return c.Position;
    }

    // A write position over the caller's span. Every slice is bounds-checked by the span, so a mistake in this file throws
    // instead of writing outside the destination.
    private ref struct Cursor(Span<byte> buffer)
    {
        private readonly Span<byte> _buffer = buffer;

        internal int Position { get; private set; }

        internal void Raw(scoped ReadOnlySpan<byte> bytes)
        {
            bytes.CopyTo(_buffer[Position..]);
            Position += bytes.Length;
        }

        // key is the member prefix, for example ,"scope": . The value follows in quotes.
        internal void Text(scoped ReadOnlySpan<byte> key, string value)
        {
            Raw(key);
            Raw("\""u8);
            Value(value);
            Raw("\""u8);
        }

        internal void List(scoped ReadOnlySpan<byte> key, ImmutableArray<string> values)
        {
            if (values.Length == 0)
            {
                return;
            }

            Raw(key);
            for (int i = 0; i < values.Length; i++)
            {
                if (i > 0)
                {
                    Raw(","u8);
                }

                Raw("\""u8);
                Value(values[i]);
                Raw("\""u8);
            }

            Raw("]"u8);
        }

        // Both numbers (the schema version and the item ordinal) and the millisecond timestamp are never negative.
        internal void Number(long value)
        {
            Span<byte> digits = stackalloc byte[20];
            int i = digits.Length;
            do
            {
                digits[--i] = (byte)('0' + (value % 10));
                value /= 10;
            }
            while (value != 0);

            Raw(digits[i..]);
        }

        private void Value(string value) => Position += Encoding.UTF8.GetBytes(value, _buffer[Position..]);
    }
}
