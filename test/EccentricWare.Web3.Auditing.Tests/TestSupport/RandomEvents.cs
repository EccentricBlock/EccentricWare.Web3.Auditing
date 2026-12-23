using System.Text;

namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>Deterministic random valid events with multibyte identifiers, for differential and size tests.</summary>
internal static class RandomEvents
{
    private static readonly string[] Alphabet = ["a", "Z", "7", "_", "-", ".", ":", "\u00E9", "\u00FC", "\u65E5", "\u0645", "\U0001D49C", "\U00020BB7"];

    public static IEnumerable<Web3AuditEvent> Generate(int count, int seed)
    {
        Random random = new(seed);
        for (int n = 0; n < count; n++)
        {
            yield return Next(random);
        }
    }

    public static Web3AuditEvent Next(Random random)
    {
        string Id(int maxBytes)
        {
            StringBuilder sb = new();
            int bytes = 0;
            int target = random.Next(1, 12);
            for (int i = 0; i < target; i++)
            {
                string piece = i == 0 ? Alphabet[random.Next(0, 3)] : Alphabet[random.Next(Alphabet.Length)];
                int pieceBytes = Encoding.UTF8.GetByteCount(piece);
                if (bytes + pieceBytes > maxBytes)
                {
                    break;
                }

                sb.Append(piece);
                bytes += pieceBytes;
            }

            return sb.ToString();
        }

        string[] Codes(int max) => Enumerable.Range(0, random.Next(0, max + 1)).Select(i => "C" + i + new string('x', random.Next(0, 20))).ToArray();
        string[] Refs(int max) => Enumerable.Range(0, random.Next(0, max + 1)).Select(i => Id(60) + i).Select(s => s.Length > 0 ? s : "r").ToArray();

        return (EventSpec.Decision() with
        {
            Scope = Id(64),
            Producer = Id(64),
            EventId = Id(63) + "e",
            OperationId = Id(64),
            AttemptId = Id(64),
            ItemOrdinal = random.Next(),
            ObservedAt = DateTimeOffset.FromUnixTimeMilliseconds(random.NextInt64(0, 253_402_300_799_999)),
            RequestReference = random.Next(2) == 0 ? null : Id(64),
            PolicyReference = random.Next(2) == 0 ? null : Id(64),
            FindingCodes = Codes(16),
            GapCodes = Codes(16).Select(c => "G" + c).ToArray(),
            EvidenceReferences = Refs(8),
            ActionWithheld = random.Next(2) == 0,
            Disposition = (AuditDisposition)random.Next(1, 6),
            Comparison = (AuditComparison)random.Next(0, 5),
        }).Build();
    }
}
