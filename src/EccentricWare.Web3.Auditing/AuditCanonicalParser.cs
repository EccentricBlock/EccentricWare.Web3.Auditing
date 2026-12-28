using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;

namespace EccentricWare.Web3.Auditing;

/// <summary>What <see cref="AuditCanonicalParser.Parse"/> made of the bytes.</summary>
internal enum AuditRecordParseResult
{
    /// <summary>Not a record this version produces. Zero, so an unset result never reads as success.</summary>
    Corrupt = 0,

    /// <summary>A canonical record. The event re-encodes to exactly the input.</summary>
    Parsed = 1,

    /// <summary>The record names a later schema version. Nothing beyond the version was interpreted.</summary>
    UnsupportedSchemaVersion = 2,
}

/// <summary>
/// The read-side counterpart of <see cref="AuditCanonicalEncoder"/>. Stored bytes are untrusted, so strictness has one owner:
/// the members are read in the encoder's order, the event is built through its public constructor, and the result is accepted
/// only when the encoder reproduces the input byte for byte. Whitespace, escapes, another order, unknown or repeated members,
/// other number spellings, invalid UTF-8 and trailing bytes all fail that comparison, so none needs a check of its own. No
/// input makes it throw, and nothing of the input leaves it except inside a parsed event.
/// </summary>
internal static class AuditCanonicalParser
{
    /// <summary>A bound on the work a damaged row can cause, above the largest valid record.</summary>
    internal const int MaxRecordBytes = JsonlAuditWriter.LargestRecordBytes;

    // More digits than any number in a record, and few enough that the value cannot overflow.
    private const int MaxDigits = 18;

    // The encoder's own names, so the two cannot disagree. Index i holds the name of the value i + 1; zero is "none".
    private static readonly byte[][] Kinds = Names<Web3AuditEventKind>(static v => AuditEncodedSize.KindName(v));
    private static readonly byte[][] Dispositions = Names<AuditDisposition>(static v => AuditEncodedSize.DispositionName(v));
    private static readonly byte[][] Comparisons = Names<AuditComparison>(static v => AuditEncodedSize.ComparisonName(v));
    private static readonly byte[][] Outcomes = Names<AuditObservedOutcome>(static v => AuditEncodedSize.OutcomeName(v));
    private static readonly byte[][] ExpectationLinks = Names<AuditExpectationLink>(static v => AuditEncodedSize.ExpectationLinkName(v));

    private delegate ReadOnlySpan<byte> NameOf<in T>(T value);

    /// <summary>Parses a stored record. <paramref name="entry"/> is non-null only for <see cref="AuditRecordParseResult.Parsed"/>.</summary>
    internal static AuditRecordParseResult Parse(ReadOnlySpan<byte> record, out Web3AuditEvent? entry)
    {
        entry = null;
        Reader r = new(record);
        if (!r.Skip("{\"v\":"u8) || !r.Number(out long version))
        {
            return AuditRecordParseResult.Corrupt;
        }

        // A later format is only recognised, never interpreted, so none of this version's limits apply to it.
        if (version > Web3AuditEvent.CurrentSchemaVersion)
        {
            return r.Next is (byte)',' or (byte)'}' ? AuditRecordParseResult.UnsupportedSchemaVersion : AuditRecordParseResult.Corrupt;
        }

        if (record.Length > MaxRecordBytes || !r.Skip(",\"kind\":"u8))
        {
            return AuditRecordParseResult.Corrupt;
        }

        int kind = r.Name(Kinds);
        long item = 0;
        long observedAt = 0;
        if (!(r.Text(",\"scope\":"u8, out string? scope)
            && r.Text(",\"producer\":"u8, out string? producer)
            && r.Text(",\"eventId\":"u8, out string? eventId)
            && r.Text(",\"operationId\":"u8, out string? operationId)
            && r.Skip(",\"item\":"u8) && r.Number(out item)
            && r.Text(",\"attemptId\":"u8, out string? attemptId)
            && r.Skip(",\"observedAt\":"u8) && r.Number(out observedAt)))
        {
            return AuditRecordParseResult.Corrupt;
        }

        if (!r.OptionalText(",\"parentEventId\":"u8, out string? parentEventId))
        {
            return AuditRecordParseResult.Corrupt;
        }

        int disposition = r.Skip(",\"disposition\":"u8) ? r.Name(Dispositions) : 0;
        int comparison = r.Skip(",\"comparison\":"u8) ? r.Name(Comparisons) : 0;
        bool withheld = r.Skip(",\"withheld\":true"u8);
        int outcome = r.Skip(",\"outcome\":"u8) ? r.Name(Outcomes) : 0;
        int expectationLink = r.Skip(",\"expectationLink\":"u8) ? r.Name(ExpectationLinks) : 0;

        // The list slots live on the stack: the constructor takes its own copy.
        Slots findingSlots = default;
        Slots gapSlots = default;
        Slots evidenceSlots = default;
        if (!(r.OptionalText(",\"requestRef\":"u8, out string? requestReference)
            && r.OptionalText(",\"expectationRef\":"u8, out string? expectationReference)
            && r.OptionalText(",\"policyRef\":"u8, out string? policyReference)
            && r.OptionalText(",\"factsRef\":"u8, out string? factsReference)
            && r.OptionalText(",\"engineRef\":"u8, out string? engineReference)
            && r.OptionalText(",\"packRef\":"u8, out string? packReference)
            && r.List(",\"findings\":["u8, findingSlots, out int findings)
            && r.List(",\"gaps\":["u8, gapSlots, out int gaps)
            && r.List(",\"evidence\":["u8, evidenceSlots, out int evidence)))
        {
            return AuditRecordParseResult.Corrupt;
        }

        Web3AuditEvent candidate;
        try
        {
            candidate = new Web3AuditEvent(
                (Web3AuditEventKind)kind, scope, producer, eventId, operationId, unchecked((int)item), attemptId,
                DateTimeOffset.FromUnixTimeMilliseconds(observedAt), parentEventId, (AuditDisposition)disposition, (AuditComparison)comparison,
                withheld, (AuditObservedOutcome)outcome, (AuditExpectationLink)expectationLink, requestReference, expectationReference,
                policyReference, factsReference, engineReference, packReference,
                ((ReadOnlySpan<string>)findingSlots)[..findings], ((ReadOnlySpan<string>)gapSlots)[..gaps], ((ReadOnlySpan<string>)evidenceSlots)[..evidence]);
        }
        catch (ArgumentException)
        {
            // A value outside its rule or range. The message names no value, and is dropped all the same.
            return AuditRecordParseResult.Corrupt;
        }

        // The one strictness check. Equal lengths also bound the buffer.
        if (candidate.GetCanonicalEncodedSize() != record.Length)
        {
            return AuditRecordParseResult.Corrupt;
        }

        Span<byte> encoded = stackalloc byte[record.Length];
        AuditCanonicalEncoder.Write(candidate, encoded);
        if (!record.SequenceEqual(encoded))
        {
            return AuditRecordParseResult.Corrupt;
        }

        entry = candidate;
        return AuditRecordParseResult.Parsed;
    }

    private static byte[][] Names<T>(NameOf<T> name)
        where T : struct, Enum =>
        [.. Enum.GetValues<T>().Skip(1).Select(value => name(value).ToArray())];

    // Room for the longest list an event can carry.
    [InlineArray(AuditFieldRules.MaxCodesPerList)]
    private struct Slots
    {
        private string _first;
    }

    // A forward-only position in the record. It only extracts: the comparison in Parse decides what is canonical.
    private ref struct Reader(ReadOnlySpan<byte> record)
    {
        private ReadOnlySpan<byte> _rest = record;

        internal readonly byte Next => _rest.IsEmpty ? (byte)0 : _rest[0];

        internal bool Skip(scoped ReadOnlySpan<byte> expected)
        {
            if (!_rest.StartsWith(expected))
            {
                return false;
            }

            _rest = _rest[expected.Length..];
            return true;
        }

        // Digits without a sign or a leading zero.
        internal bool Number(out long value)
        {
            value = 0;
            int digits = 0;
            while (digits < _rest.Length && char.IsAsciiDigit((char)_rest[digits]))
            {
                if (digits == MaxDigits)
                {
                    return false;
                }

                value = (value * 10) + (_rest[digits] - '0');
                digits++;
            }

            if (digits == 0 || (digits > 1 && _rest[0] == '0'))
            {
                return false;
            }

            _rest = _rest[digits..];
            return true;
        }

        // The value of the name that comes next, or zero. The constructor rejects a kind of zero, and the comparison rejects
        // an optional member whose name matched nothing.
        internal int Name(byte[][] names)
        {
            for (int i = 0; i < names.Length; i++)
            {
                if (Skip(names[i]))
                {
                    return i + 1;
                }
            }

            return 0;
        }

        // Nothing is escaped in a canonical record, so a value ends at the next quote.
        internal bool Text(scoped ReadOnlySpan<byte> key, [NotNullWhen(true)] out string? value)
        {
            value = null;
            return Skip(key) && Value(out value);
        }

        internal bool OptionalText(scoped ReadOnlySpan<byte> key, out string? value)
        {
            value = null;
            return !Skip(key) || Value(out value);
        }

        // An empty list is omitted, so a list that is present has at least one element.
        internal bool List(scoped ReadOnlySpan<byte> key, scoped Span<string> slots, out int count)
        {
            count = 0;
            if (!Skip(key))
            {
                return true;
            }

            do
            {
                if (count == slots.Length || !Value(out string? value))
                {
                    return false;
                }

                slots[count++] = value;
            }
            while (Skip(","u8));

            return Skip("]"u8);
        }

        private bool Value([NotNullWhen(true)] out string? value)
        {
            value = null;
            if (!Skip("\""u8))
            {
                return false;
            }

            int length = _rest.IndexOf((byte)'"');
            if (length < 0)
            {
                return false;
            }

            value = Encoding.UTF8.GetString(_rest[..length]);
            _rest = _rest[(length + 1)..];
            return true;
        }
    }
}
