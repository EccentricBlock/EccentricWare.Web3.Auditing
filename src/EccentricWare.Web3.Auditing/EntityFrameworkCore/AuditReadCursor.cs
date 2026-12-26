using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Text;

namespace EccentricWare.Web3.Auditing.EntityFrameworkCore;

// The order a paged query walks. The numbers are part of the cursor.
internal enum AuditReadOrder : byte
{
    Operation = 1,
    Time = 2,
}

/// <summary>
/// The cursor: a version, the query's order and the last row's position (time or item ordinal, then event ID), as unpadded
/// base64url. It carries no scope and is not authenticated: the scope is always the call's own argument, so a changed cursor can only
/// select another position inside it.
/// </summary>
/// <remarks>
/// shortcut: the package holds no key material, so a tampered cursor can only move the position inside the caller's own scope,
/// which the caller can already read; upgrade if a host must stop a client skipping rows.
/// </remarks>
internal static class AuditReadCursor
{
    private const byte Version = 1;
    private const int Header = 2;
    private const int MaxBytes = Header + sizeof(long) + AuditFieldRules.MaxIdentifierUtf8Bytes;

    // Null when the event ID is not an identifier, which a cursor could not be read back with.
    internal static string? TryWrite(AuditReadOrder order, long position, string eventId)
    {
        if (!IsIdentifier(eventId))
        {
            return null;
        }

        Span<byte> bytes = stackalloc byte[MaxBytes];
        bytes[0] = Version;
        bytes[1] = (byte)order;
        int length = Header;
        if (order == AuditReadOrder.Time)
        {
            BinaryPrimitives.WriteInt64BigEndian(bytes[length..], position);
            length += sizeof(long);
        }
        else
        {
            BinaryPrimitives.WriteInt32BigEndian(bytes[length..], checked((int)position));
            length += sizeof(int);
        }

        length += Encoding.UTF8.GetBytes(eventId, bytes[length..]);
        return Base64Url.EncodeToString(bytes[..length]);
    }

    // Strict: exactly what TryWrite produces for this order, and nothing else.
    internal static bool TryRead(string cursor, AuditReadOrder order, out long position, out string eventId)
    {
        position = 0;
        eventId = string.Empty;
        if (cursor.Length > EfAuditReaderOptions.LargestCursorLength)
        {
            return false;
        }

        // 128 characters decode to at most 96 bytes.
        Span<byte> bytes = stackalloc byte[96];
        if (Base64Url.DecodeFromChars(cursor, bytes, out _, out int length) != OperationStatus.Done)
        {
            return false;
        }

        // The decoder also takes padding and white space. Only the one spelling this package writes is a cursor.
        Span<char> canonical = stackalloc char[EfAuditReaderOptions.LargestCursorLength];
        int width = order == AuditReadOrder.Time ? sizeof(long) : sizeof(int);
        if (!Base64Url.TryEncodeToChars(bytes[..length], canonical, out int written)
            || !cursor.AsSpan().SequenceEqual(canonical[..written])
            || length <= Header + width
            || bytes[0] != Version
            || bytes[1] != (byte)order)
        {
            return false;
        }

        position = order == AuditReadOrder.Time
            ? BinaryPrimitives.ReadInt64BigEndian(bytes[Header..])
            : BinaryPrimitives.ReadInt32BigEndian(bytes[Header..]);
        eventId = Encoding.UTF8.GetString(bytes[(Header + width)..length]);
        return position >= 0 && IsIdentifier(eventId);
    }

    private static bool IsIdentifier(string value)
    {
        try
        {
            AuditFieldRules.RequiredIdentifier(value, nameof(value));
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
