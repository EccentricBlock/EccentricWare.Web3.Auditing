using System.Buffers;
using System.Data.Common;
using System.Text;

namespace EccentricWare.Web3.Auditing.EntityFrameworkCore;

// What a returned row must match exactly. Every text filter is compared byte for byte in the process, because the column's
// collation in the database may equate different strings. The ranges include both ends; a query without one leaves it open, so
// that a damaged number is reported as such and not as a row of another range.
internal readonly record struct AuditReadFilter(string Scope)
{
    internal string? EventId { get; init; }

    internal string? OperationId { get; init; }

    internal long MinItemOrdinal { get; init; } = long.MinValue;

    internal long MaxItemOrdinal { get; init; } = long.MaxValue;

    internal long FirstMillisecond { get; init; } = long.MinValue;

    internal long LastMillisecond { get; init; } = long.MaxValue;
}

/// <summary>
/// Rows read by <see cref="EfAuditReader{TContext}"/> without the canonical record, in the query's order. <b>Dispose the page.</b> It
/// keeps identifiers as UTF-8 in one buffer from a shared pool, which <see cref="Dispose"/> clears and returns for another read to use.
/// </summary>
/// <remarks>
/// <para>
/// <b>Check <see cref="Status"/> first.</b> A refused read, one with any status but <see cref="AuditReadStatus.Success"/>, returns a
/// page that says nothing about what is stored: <see cref="Count"/>, the indexer, <see cref="HasMore"/> and <see cref="NextCursor"/>
/// throw <see cref="InvalidOperationException"/>, so that it cannot be taken for an empty result. A serialiser or a logger that reads
/// every property of a refused page meets that exception too. <see cref="Dispose"/> works on every page.
/// </para>
/// <para>
/// Reading a row after <see cref="Dispose"/> throws <see cref="ObjectDisposedException"/>. A span taken from a row before that is not
/// revoked: never use one after the page is disposed, because the buffer then holds other data, possibly another scope's. Do not
/// dispose a page while another thread reads it.
/// </para>
/// <para>
/// The scope, and the event ID or operation ID that the query asked for, are compared with each stored row. <b>Every other value is
/// stored text that nothing has validated</b>: whoever can update the table chooses it. Only its shape is checked: a name outside
/// its vocabulary, a number out of range or an identifier that is empty or over 64 bytes, for example, fails the read instead. Which
/// characters an identifier holds, and whether the values of a row go together, are not checked.
/// </para>
/// </remarks>
public sealed class AuditRowPage : IDisposable, IAuditReadOutcome
{
    // Column order of every read command: AuditReadPlan builds it.
    private const int ScopeColumn = 0;
    private const int EventIdColumn = 1;
    private const int ProducerColumn = 2;
    private const int OperationIdColumn = 3;
    private const int ItemOrdinalColumn = 4;
    private const int AttemptIdColumn = 5;
    private const int KindColumn = 6;
    private const int ObservedAtColumn = 7;
    private const int ParentEventIdColumn = 8;
    private const int DispositionColumn = 9;
    private const int OutcomeColumn = 10;
    private const int ActionWithheldColumn = 11;
    private const int FingerprintColumn = 12;
    private const int SchemaVersionColumn = 13;

    // One byte more than the longest identifier, so that a longer value shows itself.
    private const int ReadLimit = AuditFieldRules.MaxIdentifierUtf8Bytes + 1;

    // The most buffer one row can touch: the five identifiers kept, and one value read behind them and not kept.
    private const int MaxRowBytes = 6 * ReadLimit;

    private const int TypicalRowBytes = 96;
    private const int FingerprintDigits = 16;

    private static readonly long MaxObservedAt = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    private readonly AuditReadFilter _filter;
    private readonly bool _postgres;
    private readonly int _scopeLength;
    private readonly int _eventIdLength;
    private readonly int _operationIdLength;
    private byte[]? _bytes;
    private Row[]? _rows;
    private int _used;
    private int _count;
    private string? _nextCursor;

    // A refused read: no buffer.
    private AuditRowPage(AuditReadStatus status)
    {
        _filter = new(string.Empty);
        Status = status;
    }

    // A page that rows are decoded into. The requested text filters are encoded once, at the front of the buffer.
    internal AuditRowPage(in AuditReadFilter filter, int capacity, bool postgres)
    {
        _filter = filter;
        _postgres = postgres;
        _bytes = ArrayPool<byte>.Shared.Rent((3 * AuditFieldRules.MaxIdentifierUtf8Bytes) + MaxRowBytes + (capacity * TypicalRowBytes));
        _rows = ArrayPool<Row>.Shared.Rent(capacity);
        _scopeLength = Encoding.UTF8.GetBytes(filter.Scope, _bytes);
        _eventIdLength = filter.EventId is null ? 0 : Encoding.UTF8.GetBytes(filter.EventId, _bytes.AsSpan(_scopeLength));
        _operationIdLength = filter.OperationId is null ? 0 : Encoding.UTF8.GetBytes(filter.OperationId, _bytes.AsSpan(_scopeLength + _eventIdLength));
        _used = PrefixLength;
        Status = AuditReadStatus.Success;
    }

    /// <summary>How the read ended. Check it before anything else: what a refused page has to say of rows throws.</summary>
    public AuditReadStatus Status { get; }

    /// <summary>The number of rows, 0 when no row matched.</summary>
    /// <exception cref="InvalidOperationException">The read was refused: <see cref="Status"/> is not <see cref="AuditReadStatus.Success"/>.</exception>
    public int Count
    {
        get
        {
            AuditReadRefusal.ThrowIfRefused(Status);
            return _count;
        }
    }

    /// <summary>Whether more rows matched than the page holds.</summary>
    /// <exception cref="InvalidOperationException">The read was refused: <see cref="Status"/> is not <see cref="AuditReadStatus.Success"/>.</exception>
    public bool HasMore => NextCursor is not null;

    /// <summary>The cursor for the next page, or <see langword="null"/> when <see cref="HasMore"/> is <see langword="false"/>.</summary>
    /// <exception cref="InvalidOperationException">The read was refused: <see cref="Status"/> is not <see cref="AuditReadStatus.Success"/>.</exception>
    public string? NextCursor
    {
        get
        {
            AuditReadRefusal.ThrowIfRefused(Status);
            return _nextCursor;
        }
    }

    /// <summary>One row, valid until the page is disposed.</summary>
    /// <param name="index">The zero-based position of the row in the page.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="index"/> is negative or not below <see cref="Count"/>.</exception>
    /// <exception cref="ObjectDisposedException">The page was disposed.</exception>
    /// <exception cref="InvalidOperationException">The read was refused: <see cref="Status"/> is not <see cref="AuditReadStatus.Success"/>.</exception>
    public AuditRow this[int index]
    {
        get
        {
            AuditReadRefusal.ThrowIfRefused(Status);
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, _count);
            ObjectDisposedException.ThrowIf(_rows is null, this);
            return new AuditRow(this, index);
        }
    }

    // Tests read it to prove that disposal clears it.
    internal byte[]? Buffer => _bytes;

    private int PrefixLength => _scopeLength + _eventIdLength + _operationIdLength;

    internal static AuditRowPage Refused(AuditReadStatus status) => new(status);

    /// <summary>Clears the buffer and returns it to the pool. Further calls do nothing.</summary>
    public void Dispose()
    {
        // The exchange makes a second call, or a racing one, return nothing twice: a buffer returned twice would be rented to two reads.
        byte[]? bytes = Interlocked.Exchange(ref _bytes, null);
        if (bytes is not null)
        {
            ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
        }

        Row[]? rows = Interlocked.Exchange(ref _rows, null);
        if (rows is not null)
        {
            ArrayPool<Row>.Shared.Return(rows, clearArray: true);
        }
    }

    // Reads the current row of the reader into the page. Any result but Success means the row, and with it the read, is refused.
    internal AuditReadStatus Add(DbDataReader reader)
    {
        try
        {
            return Decode(reader);
        }
        catch (Exception e) when (e is InvalidCastException or FormatException or OverflowException or InvalidOperationException)
        {
            // A column holds a value of another type, or no value: not a row this package writes.
            return AuditReadStatus.CorruptRecord;
        }
    }

    // Forgets the rows and keeps the buffers, so that one page can decode row after row.
    internal void Clear()
    {
        _used = PrefixLength;
        _count = 0;
    }

    // The cursor after the last row. False when that row's event ID could not be read back from a cursor.
    internal bool TrySetNextCursor(AuditReadOrder order)
    {
        ref readonly Row row = ref RowAt(_count - 1);
        long position = order == AuditReadOrder.Time ? row.ObservedAt : row.ItemOrdinal;
        _nextCursor = AuditReadCursor.TryWrite(order, position, Encoding.UTF8.GetString(EventId(row)));
        return _nextCursor is not null;
    }

    // Whether every column of the row equals the member of the event, so the columns and the record tell one story.
    internal bool Matches(int index, Web3AuditEvent entry)
    {
        ref readonly Row row = ref RowAt(index);
        return string.Equals(entry.Scope, _filter.Scope, StringComparison.Ordinal)
            && SameText(EventId(row), entry.EventId)
            && SameText(OperationId(row), entry.OperationId)
            && SameText(Producer(row), entry.Producer)
            && SameText(AttemptId(row), entry.AttemptId)
            && (entry.ParentEventId is null ? row.ParentLength == 0 : SameText(ParentEventId(row), entry.ParentEventId))
            && row.ItemOrdinal == entry.ItemOrdinal
            && row.ObservedAt == entry.ObservedAtUnixMilliseconds
            && row.Kind == entry.Kind
            && row.Disposition == entry.Disposition
            && row.Outcome == entry.ObservedOutcome
            && row.ActionWithheld == entry.ActionWithheld
            && row.Fingerprint == entry.ContentFingerprint
            && row.SchemaVersion == entry.SchemaVersion;
    }

    internal string Scope => _filter.Scope;

    internal ref readonly Row RowAt(int index)
    {
        Row[]? rows = _rows;
        ObjectDisposedException.ThrowIf(rows is null, this);
        return ref rows[index];
    }

    internal ReadOnlySpan<byte> EventId(in Row row) => Slice(row.Start, row.EventIdLength);

    internal ReadOnlySpan<byte> OperationId(in Row row) => Slice(row.Start + row.EventIdLength, row.OperationIdLength);

    internal ReadOnlySpan<byte> Producer(in Row row) => Slice(row.Start + row.EventIdLength + row.OperationIdLength, row.ProducerLength);

    internal ReadOnlySpan<byte> AttemptId(in Row row) => Slice(row.Start + row.EventIdLength + row.OperationIdLength + row.ProducerLength, row.AttemptIdLength);

    internal ReadOnlySpan<byte> ParentEventId(in Row row) => Slice(row.Start + row.EventIdLength + row.OperationIdLength + row.ProducerLength + row.AttemptIdLength, row.ParentLength);

    // The requested string where the query filtered on it, which each row was compared with; otherwise a new string.
    internal string EventIdText(in Row row) => _filter.EventId ?? Encoding.UTF8.GetString(EventId(row));

    internal string OperationIdText(in Row row) => _filter.OperationId ?? Encoding.UTF8.GetString(OperationId(row));

    private ReadOnlySpan<byte> Slice(int start, int length)
    {
        byte[]? bytes = _bytes;
        ObjectDisposedException.ThrowIf(bytes is null, this);
        return bytes.AsSpan(start, length);
    }

    private static bool SameText(ReadOnlySpan<byte> stored, string value)
    {
        Span<byte> encoded = stackalloc byte[AuditFieldRules.MaxIdentifierUtf8Bytes];
        return Encoding.UTF8.TryGetBytes(value, encoded, out int length) && stored.SequenceEqual(encoded[..length]);
    }

    private AuditReadStatus Decode(DbDataReader reader)
    {
        Reserve();
        Row row = new() { Start = _used };
        int at = _used;

        // The filters come first: a row the database matched and the bytes do not is never interpreted further.
        if (!TryCopy(reader, ScopeColumn, at, out int length) || !Value(at, length).SequenceEqual(Value(0, _scopeLength)))
        {
            return AuditReadStatus.IntegrityViolation;
        }

        bool copied = TryCopy(reader, EventIdColumn, at, out length);
        if (_filter.EventId is not null && !(copied && Value(at, length).SequenceEqual(Value(_scopeLength, _eventIdLength))))
        {
            return AuditReadStatus.IntegrityViolation;
        }

        if (!copied)
        {
            return AuditReadStatus.CorruptRecord;
        }

        row.EventIdLength = (byte)length;
        at += length;

        copied = TryCopy(reader, OperationIdColumn, at, out length);
        if (_filter.OperationId is not null && !(copied && Value(at, length).SequenceEqual(Value(_scopeLength + _eventIdLength, _operationIdLength))))
        {
            return AuditReadStatus.IntegrityViolation;
        }

        if (!copied)
        {
            return AuditReadStatus.CorruptRecord;
        }

        row.OperationIdLength = (byte)length;
        at += length;

        if (!TryInteger(reader, ItemOrdinalColumn, out long item) || !TryInteger(reader, ObservedAtColumn, out long observedAt))
        {
            return AuditReadStatus.CorruptRecord;
        }

        if (item < _filter.MinItemOrdinal || item > _filter.MaxItemOrdinal || observedAt < _filter.FirstMillisecond || observedAt > _filter.LastMillisecond)
        {
            return AuditReadStatus.IntegrityViolation;
        }

        if (!TryInteger(reader, SchemaVersionColumn, out long version) || version < 1)
        {
            return AuditReadStatus.CorruptRecord;
        }

        if (version > Web3AuditEvent.CurrentSchemaVersion)
        {
            return AuditReadStatus.UnsupportedSchemaVersion;
        }

        if (item is < 0 or > int.MaxValue || observedAt < 0 || observedAt > MaxObservedAt)
        {
            return AuditReadStatus.CorruptRecord;
        }

        row.ItemOrdinal = (int)item;
        row.ObservedAt = observedAt;
        row.SchemaVersion = (int)version;

        if (!TryCopy(reader, ProducerColumn, at, out length))
        {
            return AuditReadStatus.CorruptRecord;
        }

        row.ProducerLength = (byte)length;
        at += length;

        if (!TryCopy(reader, AttemptIdColumn, at, out length))
        {
            return AuditReadStatus.CorruptRecord;
        }

        row.AttemptIdLength = (byte)length;
        at += length;

        if (!reader.IsDBNull(ParentEventIdColumn))
        {
            if (!TryCopy(reader, ParentEventIdColumn, at, out length))
            {
                return AuditReadStatus.CorruptRecord;
            }

            row.ParentLength = (byte)length;
            at += length;
        }

        // The names and the fingerprint are read behind the identifiers and not kept.
        if (!TryCopy(reader, KindColumn, at, out length) || (row.Kind = KindOf(Value(at, length))) == Web3AuditEventKind.None)
        {
            return AuditReadStatus.CorruptRecord;
        }

        if (!reader.IsDBNull(DispositionColumn)
            && (!TryCopy(reader, DispositionColumn, at, out length) || (row.Disposition = DispositionOf(Value(at, length))) == AuditDisposition.None))
        {
            return AuditReadStatus.CorruptRecord;
        }

        if (!reader.IsDBNull(OutcomeColumn)
            && (!TryCopy(reader, OutcomeColumn, at, out length) || (row.Outcome = OutcomeOf(Value(at, length))) == AuditObservedOutcome.None))
        {
            return AuditReadStatus.CorruptRecord;
        }

        if (!TryBoolean(reader, ActionWithheldColumn, out bool withheld)
            || !TryCopy(reader, FingerprintColumn, at, out length)
            || !TryHex(Value(at, length), out ulong fingerprint))
        {
            return AuditReadStatus.CorruptRecord;
        }

        row.ActionWithheld = withheld;
        row.Fingerprint = fingerprint;
        _rows![_count++] = row;
        _used = at;
        return AuditReadStatus.Success;
    }

    private Span<byte> Value(int start, int length) => _bytes.AsSpan(start, length);

    // Copies a text column to a position in the buffer. False: it is empty or longer than any identifier.
    private bool TryCopy(DbDataReader reader, int column, int at, out int length)
    {
        // Both providers hand out a BLOB's bytes as if they were text's. SQLite stores one in any column, and orders it after every
        // text, where a cursor made from the converted value would never pass it; PostgreSQL holds one only in a column that was
        // altered. Asking for the stored type allocates nothing.
        if (reader.GetFieldType(column) != typeof(string))
        {
            length = 0;
            return false;
        }

        if (_postgres)
        {
            // Npgsql copies the stored UTF-8 and allocates nothing.
            length = (int)reader.GetBytes(column, 0, _bytes, at, ReadLimit);
        }
        else if (!Encoding.UTF8.TryGetBytes(reader.GetString(column), _bytes.AsSpan(at, ReadLimit), out length))
        {
            // Microsoft.Data.Sqlite's byte accessors allocate more than a string does, so the string is read.
            length = 0;
            return false;
        }

        return length is > 0 and <= AuditFieldRules.MaxIdentifierUtf8Bytes;
    }

    // SQLite stores any value in any column and converts on reading, so its stored type is checked.
    private bool TryInteger(DbDataReader reader, int column, out long value)
    {
        if (!_postgres && reader.GetFieldType(column) != typeof(long))
        {
            value = 0;
            return false;
        }

        value = reader.GetInt64(column);
        return true;
    }

    private bool TryBoolean(DbDataReader reader, int column, out bool value)
    {
        if (_postgres)
        {
            value = reader.GetBoolean(column);
            return true;
        }

        bool integer = TryInteger(reader, column, out long stored);
        value = stored == 1;
        return integer && stored is 0 or 1;
    }

    // Room for one more row, in a larger buffer when this one is nearly full.
    private void Reserve()
    {
        byte[] bytes = _bytes!;
        if (bytes.Length - _used >= MaxRowBytes)
        {
            return;
        }

        byte[] larger = ArrayPool<byte>.Shared.Rent(Math.Max(bytes.Length * 2, _used + MaxRowBytes));
        bytes.AsSpan(0, _used).CopyTo(larger);
        _bytes = larger;
        ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
    }

    // The three vocabularies, by the encoder's own names without their quotes.
    private static Web3AuditEventKind KindOf(ReadOnlySpan<byte> name)
    {
        for (Web3AuditEventKind value = Web3AuditEventKind.Verification; value <= Web3AuditEventKind.Outcome; value++)
        {
            if (name.SequenceEqual(AuditEncodedSize.KindName(value)[1..^1]))
            {
                return value;
            }
        }

        return Web3AuditEventKind.None;
    }

    private static AuditDisposition DispositionOf(ReadOnlySpan<byte> name)
    {
        for (AuditDisposition value = AuditDisposition.Allow; value <= AuditDisposition.NotRun; value++)
        {
            if (name.SequenceEqual(AuditEncodedSize.DispositionName(value)[1..^1]))
            {
                return value;
            }
        }

        return AuditDisposition.None;
    }

    private static AuditObservedOutcome OutcomeOf(ReadOnlySpan<byte> name)
    {
        for (AuditObservedOutcome value = AuditObservedOutcome.NotDispatched; value <= AuditObservedOutcome.Unknown; value++)
        {
            if (name.SequenceEqual(AuditEncodedSize.OutcomeName(value)[1..^1]))
            {
                return value;
            }
        }

        return AuditObservedOutcome.None;
    }

    // Exactly sixteen lower-case hexadecimal digits, as the writer stores a fingerprint.
    private static bool TryHex(ReadOnlySpan<byte> digits, out ulong value)
    {
        value = 0;
        if (digits.Length != FingerprintDigits)
        {
            return false;
        }

        foreach (byte digit in digits)
        {
            int nibble = digit switch
            {
                >= (byte)'0' and <= (byte)'9' => digit - '0',
                >= (byte)'a' and <= (byte)'f' => digit - 'a' + 10,
                _ => -1,
            };
            if (nibble < 0)
            {
                return false;
            }

            value = (value << 4) | (uint)nibble;
        }

        return true;
    }

    // One row's numbers and the lengths of its identifiers, which lie one after another from Start.
    internal struct Row
    {
        internal int Start;
        internal byte EventIdLength;
        internal byte OperationIdLength;
        internal byte ProducerLength;
        internal byte AttemptIdLength;
        internal byte ParentLength;
        internal bool ActionWithheld;
        internal int ItemOrdinal;
        internal int SchemaVersion;
        internal long ObservedAt;
        internal ulong Fingerprint;
        internal Web3AuditEventKind Kind;
        internal AuditDisposition Disposition;
        internal AuditObservedOutcome Outcome;
    }
}

/// <summary>
/// One row of an <see cref="AuditRowPage"/>. It is a view: every member reads the page, and throws
/// <see cref="ObjectDisposedException"/> once the page is disposed. The identifiers are UTF-8 spans over the page's buffer, which
/// cost nothing, with methods that return a string. A default value belongs to no page, and every member of it throws
/// <see cref="InvalidOperationException"/>.
/// </summary>
public readonly struct AuditRow
{
    private readonly AuditRowPage _page;
    private readonly int _index;

    internal AuditRow(AuditRowPage page, int index)
    {
        _page = page;
        _index = index;
    }

    // A default value of the struct is a row of no page.
    private AuditRowPage Page => _page ?? throw new InvalidOperationException("This AuditRow is not a row of a page: take rows from AuditRowPage's indexer.");

    /// <summary>The scope the read asked for. Every row was compared with it byte for byte.</summary>
    public string Scope
    {
        get
        {
            _ = Page.RowAt(_index);
            return Page.Scope;
        }
    }

    /// <summary>The event ID as UTF-8. Do not use the span after the page is disposed.</summary>
    public ReadOnlySpan<byte> EventIdUtf8 => Page.EventId(Page.RowAt(_index));

    /// <summary>The producing component as UTF-8. Do not use the span after the page is disposed.</summary>
    public ReadOnlySpan<byte> ProducerUtf8 => Page.Producer(Page.RowAt(_index));

    /// <summary>The operation ID as UTF-8. Do not use the span after the page is disposed.</summary>
    public ReadOnlySpan<byte> OperationIdUtf8 => Page.OperationId(Page.RowAt(_index));

    /// <summary>The attempt ID as UTF-8. Do not use the span after the page is disposed.</summary>
    public ReadOnlySpan<byte> AttemptIdUtf8 => Page.AttemptId(Page.RowAt(_index));

    /// <summary>The parent event ID as UTF-8, empty when the row has none. Do not use the span after the page is disposed.</summary>
    public ReadOnlySpan<byte> ParentEventIdUtf8 => Page.ParentEventId(Page.RowAt(_index));

    /// <summary>The zero-based item within the operation.</summary>
    public int ItemOrdinal => Page.RowAt(_index).ItemOrdinal;

    /// <summary>The role of the event.</summary>
    public Web3AuditEventKind Kind => Page.RowAt(_index).Kind;

    /// <summary>When the host said it observed the fact, in UTC, to whole milliseconds. It is not a causal order.</summary>
    public DateTimeOffset ObservedAt => DateTimeOffset.FromUnixTimeMilliseconds(Page.RowAt(_index).ObservedAt);

    /// <summary>The policy decision, or <see cref="AuditDisposition.None"/>.</summary>
    public AuditDisposition Disposition => Page.RowAt(_index).Disposition;

    /// <summary>The observed outcome, or <see cref="AuditObservedOutcome.None"/>.</summary>
    public AuditObservedOutcome ObservedOutcome => Page.RowAt(_index).Outcome;

    /// <summary>Whether the host withheld the action.</summary>
    public bool ActionWithheld => Page.RowAt(_index).ActionWithheld;

    /// <summary>The stored <see cref="Web3AuditEvent.ContentFingerprint"/>. Nothing has compared it with a record.</summary>
    public ulong ContentFingerprint => Page.RowAt(_index).Fingerprint;

    /// <summary>The schema version of the row's record, at most <see cref="Web3AuditEvent.CurrentSchemaVersion"/>.</summary>
    public int SchemaVersion => Page.RowAt(_index).SchemaVersion;

    /// <summary>The event ID. It allocates a string unless the read asked for this event.</summary>
    public string GetEventId() => Page.EventIdText(Page.RowAt(_index));

    /// <summary>The producing component, as a new string.</summary>
    public string GetProducer() => System.Text.Encoding.UTF8.GetString(ProducerUtf8);

    /// <summary>The operation ID. It allocates a string unless the read asked for this operation.</summary>
    public string GetOperationId() => Page.OperationIdText(Page.RowAt(_index));

    /// <summary>The attempt ID, as a new string.</summary>
    public string GetAttemptId() => System.Text.Encoding.UTF8.GetString(AttemptIdUtf8);

    /// <summary>The parent event ID as a new string, or <see langword="null"/> when the row has none.</summary>
    public string? GetParentEventId()
    {
        ReadOnlySpan<byte> parent = ParentEventIdUtf8;
        return parent.IsEmpty ? null : System.Text.Encoding.UTF8.GetString(parent);
    }
}
