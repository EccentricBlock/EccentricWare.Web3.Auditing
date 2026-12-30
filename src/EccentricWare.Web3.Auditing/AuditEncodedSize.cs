using System.Collections.Immutable;
using System.Text;

namespace EccentricWare.Web3.Auditing;

/// <summary>Where <see cref="AuditEncodedSize.Walk"/> puts the canonical record, piece by piece and in order.</summary>
internal interface IAuditRecordSink
{
    /// <summary>Takes bytes of the record as they stand.</summary>
    void Raw(scoped ReadOnlySpan<byte> bytes);

    /// <summary>Takes one value, to be encoded as UTF-8. The quotes around it arrive through <see cref="Raw"/>.</summary>
    void Value(string value);
}

/// <summary>
/// The canonical record: one compact JSON object, with no trailing newline, a fixed member order and absent optional members
/// omitted. <see cref="Walk"/> is the one walker that produces it (the parser reads it in the same order): the size and
/// fingerprint pass here and the byte encoder, <see cref="AuditCanonicalEncoder"/>, are its two sinks. The canonical encoded size of an event is the UTF-8 byte
/// length of that record and the content fingerprint is the FNV-1a 64-bit hash of exactly those bytes; to measure them nothing is
/// built, each piece is counted and hashed as it is produced. Validation guarantees that no value needs JSON escaping, so the
/// model stays exact. The model and the fingerprint are specified at https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/main/docs/encoded-size-model.md,
/// and the tests compare both sinks with an independent encoder.
/// </summary>
internal static class AuditEncodedSize
{
    private const ulong FnvOffsetBasis = 0xcbf29ce484222325;
    private const ulong FnvPrime = 0x100000001b3;

    // Identifiers are at most 64 UTF-8 bytes and codes at most 48 ASCII bytes. 256 leaves room for any one value.
    private const int ValueBufferBytes = 256;

    /// <summary>Measures and fingerprints <paramref name="e"/>. The size is also the length of the hashed byte sequence.</summary>
    internal static int Measure(Web3AuditEvent e, out ulong fingerprint)
    {
        Accumulator a = new(FnvOffsetBasis);
        Walk(e, ref a);
        fingerprint = a.Hash;
        return a.Size;
    }

    /// <summary>
    /// Gives the canonical record of <paramref name="e"/> to <paramref name="sink"/>: the member order, the omission rules, the
    /// list framing and the number formatting. A change to any of them is a change of schema.
    /// </summary>
    internal static void Walk<TSink>(Web3AuditEvent e, ref TSink sink)
        where TSink : struct, IAuditRecordSink, allows ref struct
    {
        sink.Raw("{\"v\":"u8);
        Number(ref sink, Web3AuditEvent.CurrentSchemaVersion);
        sink.Raw(",\"kind\":"u8);
        sink.Raw(KindName(e.Kind));
        Text(ref sink, ",\"scope\":"u8, e.Scope);
        Text(ref sink, ",\"producer\":"u8, e.Producer);
        Text(ref sink, ",\"eventId\":"u8, e.EventId);
        Text(ref sink, ",\"operationId\":"u8, e.OperationId);
        sink.Raw(",\"item\":"u8);
        Number(ref sink, e.ItemOrdinal);
        Text(ref sink, ",\"attemptId\":"u8, e.AttemptId);
        sink.Raw(",\"observedAt\":"u8);
        Number(ref sink, e.ObservedAtUnixMilliseconds);

        OptionalText(ref sink, ",\"parentEventId\":"u8, e.ParentEventId);

        if (e.Disposition != AuditDisposition.None)
        {
            sink.Raw(",\"disposition\":"u8);
            sink.Raw(DispositionName(e.Disposition));
        }

        if (e.Comparison != AuditComparison.None)
        {
            sink.Raw(",\"comparison\":"u8);
            sink.Raw(ComparisonName(e.Comparison));
        }

        if (e.ActionWithheld)
        {
            sink.Raw(",\"withheld\":true"u8);
        }

        if (e.ObservedOutcome != AuditObservedOutcome.None)
        {
            sink.Raw(",\"outcome\":"u8);
            sink.Raw(OutcomeName(e.ObservedOutcome));
        }

        if (e.ExpectationLink != AuditExpectationLink.Unspecified)
        {
            sink.Raw(",\"expectationLink\":"u8);
            sink.Raw(ExpectationLinkName(e.ExpectationLink));
        }

        OptionalText(ref sink, ",\"requestRef\":"u8, e.RequestReference);
        OptionalText(ref sink, ",\"expectationRef\":"u8, e.ExpectationReference);
        OptionalText(ref sink, ",\"policyRef\":"u8, e.PolicyReference);
        OptionalText(ref sink, ",\"factsRef\":"u8, e.FactsReference);
        OptionalText(ref sink, ",\"engineRef\":"u8, e.EngineReference);
        OptionalText(ref sink, ",\"packRef\":"u8, e.PackReference);

        List(ref sink, ",\"findings\":["u8, e.FindingCodes);
        List(ref sink, ",\"gaps\":["u8, e.GapCodes);
        List(ref sink, ",\"evidence\":["u8, e.EvidenceReferences);
        sink.Raw("}"u8);
    }

    // key is the member prefix, for example ,"scope": . The value follows in quotes.
    private static void Text<TSink>(ref TSink sink, scoped ReadOnlySpan<byte> key, string value)
        where TSink : struct, IAuditRecordSink, allows ref struct
    {
        sink.Raw(key);
        Quoted(ref sink, value);
    }

    private static void OptionalText<TSink>(ref TSink sink, scoped ReadOnlySpan<byte> key, string? value)
        where TSink : struct, IAuditRecordSink, allows ref struct
    {
        if (value is not null)
        {
            Text(ref sink, key, value);
        }
    }

    // key is the member prefix up to and including the opening bracket. An empty list is omitted.
    private static void List<TSink>(ref TSink sink, scoped ReadOnlySpan<byte> key, ImmutableArray<string> values)
        where TSink : struct, IAuditRecordSink, allows ref struct
    {
        if (values.Length == 0)
        {
            return;
        }

        sink.Raw(key);
        for (int i = 0; i < values.Length; i++)
        {
            if (i > 0)
            {
                sink.Raw(","u8);
            }

            Quoted(ref sink, values[i]);
        }

        sink.Raw("]"u8);
    }

    private static void Quoted<TSink>(ref TSink sink, string value)
        where TSink : struct, IAuditRecordSink, allows ref struct
    {
        sink.Raw("\""u8);
        sink.Value(value);
        sink.Raw("\""u8);
    }

    // The schema version, the item ordinal and the millisecond timestamp are never negative.
    private static void Number<TSink>(ref TSink sink, long value)
        where TSink : struct, IAuditRecordSink, allows ref struct
    {
        Span<byte> digits = stackalloc byte[20];
        int i = digits.Length;
        do
        {
            digits[--i] = (byte)('0' + (value % 10));
            value /= 10;
        }
        while (value != 0);

        sink.Raw(digits[i..]);
    }

    private struct Accumulator(ulong hash) : IAuditRecordSink
    {
        internal int Size;
        internal ulong Hash = hash;

        public void Raw(scoped ReadOnlySpan<byte> bytes)
        {
            ulong h = Hash;
            foreach (byte b in bytes)
            {
                h = (h ^ b) * FnvPrime;
            }

            Hash = h;
            Size += bytes.Length;
        }

        public void Value(string value)
        {
            Span<byte> buffer = stackalloc byte[ValueBufferBytes];
            int written = Encoding.UTF8.GetBytes(value, buffer);
            Raw(buffer[..written]);
        }
    }

    internal static ReadOnlySpan<byte> KindName(Web3AuditEventKind kind) => kind switch
    {
        Web3AuditEventKind.Verification => "\"verification\""u8,
        Web3AuditEventKind.Decision => "\"decision\""u8,
        _ => "\"outcome\""u8,
    };

    internal static ReadOnlySpan<byte> DispositionName(AuditDisposition value) => value switch
    {
        AuditDisposition.Allow => "\"allow\""u8,
        AuditDisposition.Deny => "\"deny\""u8,
        AuditDisposition.Review => "\"review\""u8,
        AuditDisposition.Unknown => "\"unknown\""u8,
        _ => "\"notRun\""u8,
    };

    internal static ReadOnlySpan<byte> ComparisonName(AuditComparison value) => value switch
    {
        AuditComparison.Match => "\"match\""u8,
        AuditComparison.Mismatch => "\"mismatch\""u8,
        AuditComparison.NotRequested => "\"notRequested\""u8,
        _ => "\"incomplete\""u8,
    };

    internal static ReadOnlySpan<byte> OutcomeName(AuditObservedOutcome value) => value switch
    {
        AuditObservedOutcome.NotDispatched => "\"notDispatched\""u8,
        AuditObservedOutcome.Succeeded => "\"succeeded\""u8,
        AuditObservedOutcome.Failed => "\"failed\""u8,
        _ => "\"unknown\""u8,
    };

    internal static ReadOnlySpan<byte> ExpectationLinkName(AuditExpectationLink value) => value switch
    {
        AuditExpectationLink.Linked => "\"linked\""u8,
        AuditExpectationLink.Missing => "\"missing\""u8,
        AuditExpectationLink.SuppliedIncomplete => "\"suppliedIncomplete\""u8,
        _ => "\"optionalAbsent\""u8,
    };
}
