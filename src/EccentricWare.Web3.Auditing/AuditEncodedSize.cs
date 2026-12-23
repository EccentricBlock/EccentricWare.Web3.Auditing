using System.Collections.Immutable;
using System.Text;

namespace EccentricWare.Web3.Auditing;

/// <summary>
/// The canonical record, measured and fingerprinted in one pass. The canonical encoded size of an event is the UTF-8 byte
/// length of one compact JSON object, with no trailing newline, a fixed member order and absent optional members omitted.
/// The content fingerprint is the FNV-1a 64-bit hash of exactly those bytes. Nothing is built: each piece of the record is
/// counted and hashed as it is produced. Validation guarantees that no value needs JSON escaping, so the model stays exact.
/// The model and the fingerprint are specified at https://github.com/EccentricBlock/EccentricWare.Web3.Auditing/blob/main/docs/encoded-size-model.md, and the tests compare both with an
/// independent encoder.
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

        a.Raw("{\"v\":"u8);
        a.Number(Web3AuditEvent.CurrentSchemaVersion);
        a.Raw(",\"kind\":"u8);
        a.Raw(KindName(e.Kind));
        a.Text(",\"scope\":"u8, e.Scope);
        a.Text(",\"producer\":"u8, e.Producer);
        a.Text(",\"eventId\":"u8, e.EventId);
        a.Text(",\"operationId\":"u8, e.OperationId);
        a.Raw(",\"item\":"u8);
        a.Number(e.ItemOrdinal);
        a.Text(",\"attemptId\":"u8, e.AttemptId);
        a.Raw(",\"observedAt\":"u8);
        a.Number(e.ObservedAtUnixMilliseconds);

        if (e.ParentEventId is not null)
        {
            a.Text(",\"parentEventId\":"u8, e.ParentEventId);
        }

        if (e.Disposition != AuditDisposition.None)
        {
            a.Raw(",\"disposition\":"u8);
            a.Raw(DispositionName(e.Disposition));
        }

        if (e.Comparison != AuditComparison.None)
        {
            a.Raw(",\"comparison\":"u8);
            a.Raw(ComparisonName(e.Comparison));
        }

        if (e.ActionWithheld)
        {
            a.Raw(",\"withheld\":true"u8);
        }

        if (e.ObservedOutcome != AuditObservedOutcome.None)
        {
            a.Raw(",\"outcome\":"u8);
            a.Raw(OutcomeName(e.ObservedOutcome));
        }

        if (e.ExpectationLink != AuditExpectationLink.Unspecified)
        {
            a.Raw(",\"expectationLink\":"u8);
            a.Raw(ExpectationLinkName(e.ExpectationLink));
        }

        if (e.RequestReference is not null)
        {
            a.Text(",\"requestRef\":"u8, e.RequestReference);
        }

        if (e.ExpectationReference is not null)
        {
            a.Text(",\"expectationRef\":"u8, e.ExpectationReference);
        }

        if (e.PolicyReference is not null)
        {
            a.Text(",\"policyRef\":"u8, e.PolicyReference);
        }

        if (e.FactsReference is not null)
        {
            a.Text(",\"factsRef\":"u8, e.FactsReference);
        }

        if (e.EngineReference is not null)
        {
            a.Text(",\"engineRef\":"u8, e.EngineReference);
        }

        if (e.PackReference is not null)
        {
            a.Text(",\"packRef\":"u8, e.PackReference);
        }

        a.List(",\"findings\":["u8, e.FindingCodes);
        a.List(",\"gaps\":["u8, e.GapCodes);
        a.List(",\"evidence\":["u8, e.EvidenceReferences);
        a.Raw("}"u8);

        fingerprint = a.Hash;
        return a.Size;
    }

    private struct Accumulator(ulong hash)
    {
        internal int Size;
        internal ulong Hash = hash;

        internal void Raw(ReadOnlySpan<byte> bytes)
        {
            ulong h = Hash;
            foreach (byte b in bytes)
            {
                h = (h ^ b) * FnvPrime;
            }

            Hash = h;
            Size += bytes.Length;
        }

        // key is the member prefix, for example ,"scope": . The value follows in quotes.
        internal void Text(ReadOnlySpan<byte> key, string value)
        {
            Raw(key);
            Raw("\""u8);
            Value(value);
            Raw("\""u8);
        }

        internal void List(ReadOnlySpan<byte> key, ImmutableArray<string> values)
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

        private void Value(string value)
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
