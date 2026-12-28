using System.Buffers.Text;
using System.Text;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>The cursor holds a position and nothing else, and only the exact spelling this package writes is read.</summary>
[TestClass]
public sealed class EfAuditReadCursorTests
{
    private static string Token(params byte[] bytes) => Base64Url.EncodeToString(bytes);

    private static byte[] Bytes(byte version, AuditReadOrder order, long position, string eventId)
    {
        byte[] number = BitConverter.GetBytes(position);
        Array.Reverse(number);
        return [version, (byte)order, .. order == AuditReadOrder.Time ? number : number[4..], .. Encoding.UTF8.GetBytes(eventId)];
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ACursor_RoundTripsItsOrderPositionAndEventId_WithinTheLimit_AndCarriesNothingElse()
    {
        string longest = new('z', 64);
        foreach ((AuditReadOrder order, long position, string id) in new[]
        {
            (AuditReadOrder.Time, 0L, "a"), (AuditReadOrder.Time, 253_402_300_799_999L, longest), (AuditReadOrder.Operation, int.MaxValue, longest),
            (AuditReadOrder.Operation, 3L, "evt:1.a_b-c"),
        })
        {
            string cursor = AuditReadCursor.TryWrite(order, position, id)!;

            Assert.IsLessThanOrEqualTo(128, cursor.Length);
            Assert.AreEqual(Token(Bytes(1, order, position, id)), cursor, "version, order, position and event ID: no scope");
            Assert.IsTrue(AuditReadCursor.TryRead(cursor, order, out long read, out string eventId));
            Assert.AreEqual((position, id), (read, eventId));
        }

        Assert.IsNull(AuditReadCursor.TryWrite(AuditReadOrder.Time, 0, "not an identifier"));
    }

    public static IEnumerable<object[]> Refused()
    {
        // Sixteen bytes, so the last character has four bits that decode to nothing.
        string good = AuditReadCursor.TryWrite(AuditReadOrder.Time, 5, "evt-12")!;
        yield return ["empty", string.Empty];
        yield return ["padded", good + "="];
        yield return ["white space inside", good.Insert(4, " ")];
        yield return ["a trailing new line", good + "\n"];
        yield return ["other trailing bits", good[..^1] + (char)(good[^1] + 1)];
        yield return ["truncated to the header", Token(1, (byte)AuditReadOrder.Time)];
        yield return ["no event ID", Token(Bytes(1, AuditReadOrder.Time, 5, string.Empty))];
        yield return ["another version", Token(Bytes(2, AuditReadOrder.Time, 5, "evt-1"))];
        yield return ["another order", AuditReadCursor.TryWrite(AuditReadOrder.Operation, 5, "evt-123456")!];
        yield return ["a negative position", Token(Bytes(1, AuditReadOrder.Time, -1, "evt-1"))];
        yield return ["an event ID outside the rule", Token(Bytes(1, AuditReadOrder.Time, 5, "evt 1"))];
        yield return ["SQL in the event ID", Token(Bytes(1, AuditReadOrder.Time, 5, "x' OR '1'='1"))];
        yield return ["an event ID that is not UTF-8", Token([1, 2, 0, 0, 0, 0, 0, 0, 0, 5, 0xC3])];
        yield return ["not base64url", "!!!!"];
        yield return ["standard base64", "AQI+/w=="];
        yield return ["over 128 characters", new string('A', 129)];
        yield return ["a megabyte", new string('A', 1 << 20)];
        yield return ["quotes", "'; DROP TABLE web3_audit_events; --"];
    }

    [TestMethod]
    [DynamicData(nameof(Refused))]
    [Timeout(60_000)]
    public async Task ACursorThisPackageDidNotWrite_IsInvalid_WithNoContextAndNoThrow(string what, string cursor)
    {
        Assert.IsFalse(AuditReadCursor.TryRead(cursor, AuditReadOrder.Time, out _, out _), what);
        TestContextFactory factory = new(_ => Assert.Fail("a context was created"));
        EfAuditReader<AuditTestContext> reader = ReadHost.Reader(factory);

        using AuditRowPage rows = await reader.ReadRowsByTimeAsync("tenant-a", ReadEvents.At(0), ReadEvents.At(1), 1, cursor, CancellationToken.None);
        AuditEventPage events = await reader.ReadEventsByTimeAsync("tenant-a", ReadEvents.At(0), ReadEvents.At(1), 1, cursor, CancellationToken.None);

        Assert.AreEqual(AuditReadStatus.InvalidCursor, rows.Status, what);
        Assert.AreEqual(AuditReadStatus.InvalidCursor, events.Status, what);
        Assert.IsNull(rows.NextCursor);
        Assert.AreEqual(0, factory.Creates);
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ACursorOfOneCharacterOverTheLimit_IsRefusedForItsLength_HoweverItWouldDecode()
    {
        // 74 bytes is the longest cursor written; 97 bytes would encode to 130 characters.
        Assert.IsFalse(AuditReadCursor.TryRead(Token(Bytes(1, AuditReadOrder.Time, 5, new string('z', 87))), AuditReadOrder.Time, out _, out _));
    }

    [TestMethod]
    [Timeout(60_000)]
    public void RandomText_NeverThrows_AndIsReadOnlyIfItIsCanonical()
    {
        const int Seed = 20261226;
        Random random = new(Seed);
        int accepted = 0;
        for (int i = 0; i < 20_000; i++)
        {
            byte[] bytes = new byte[random.Next(0, 90)];
            random.NextBytes(bytes);

            if (bytes.Length > 1 && i % 2 == 0)
            {
                bytes[0] = 1;
                bytes[1] = (byte)(1 + (i % 4 / 2));
            }

            AuditReadOrder order = i % 3 == 0 ? AuditReadOrder.Operation : AuditReadOrder.Time;

            // Random bytes are almost never an event ID, so some cases get the header of their order, a random position of its width
            // that is not negative, and one.
            if (i % 5 == 0)
            {
                byte[] stored = new byte[order == AuditReadOrder.Time ? sizeof(long) : sizeof(int)];
                random.NextBytes(stored);
                stored[0] &= 0x7F;
                bytes = [1, (byte)order, .. stored, .. "evt-"u8, (byte)('a' + (i % 26))];
            }

            string cursor = Base64Url.EncodeToString(bytes);
            if (AuditReadCursor.TryRead(cursor, order, out long position, out string eventId))
            {
                accepted++;
                Assert.AreEqual(cursor, AuditReadCursor.TryWrite(order, position, eventId), $"seed {Seed}, case {i}");
            }
        }

        Assert.IsGreaterThan(100, accepted, "the cases that are read back are what the assertion is about");
    }
}
