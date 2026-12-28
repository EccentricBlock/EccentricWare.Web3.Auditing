using System.Collections;
using System.Data.Common;
using System.Text;

namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>
/// One row of the reader's projection that allocates nothing of its own except what a provider would: <see cref="GetString"/> returns
/// a new string each time, and <see cref="GetBytes"/> copies bytes encoded beforehand. It lets a test measure what the row decoder
/// itself allocates.
/// </summary>
internal sealed class SyntheticReader(params object?[] values) : DbDataReader
{
    private readonly object?[] _values = values;
    private readonly byte[]?[] _utf8 = [.. values.Select(v => v is string s ? Encoding.UTF8.GetBytes(s) : null)];
    private readonly char[]?[] _chars = [.. values.Select(v => (v as string)?.ToCharArray())];

    public override int FieldCount => _values.Length;

    public override bool IsDBNull(int ordinal) => _values[ordinal] is null;

    // A null for a column that may not be null fails as a provider's does.
    public override string GetString(int ordinal) => new(_chars[ordinal] ?? throw new InvalidCastException());

    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length)
    {
        byte[] stored = _utf8[ordinal] ?? throw new InvalidCastException();
        int count = Math.Min(length, stored.Length);
        stored.AsSpan(0, count).CopyTo(buffer.AsSpan(bufferOffset));
        return count;
    }

    public override long GetInt64(int ordinal) => (long)_values[ordinal]!;

    public override bool GetBoolean(int ordinal) => (bool)_values[ordinal]!;

    public override Type GetFieldType(int ordinal) => _values[ordinal] switch
    {
        long => typeof(long),
        bool => typeof(bool),
        _ => typeof(string),
    };

    public override object this[int ordinal] => throw new NotSupportedException();

    public override object this[string name] => throw new NotSupportedException();

    public override int Depth => 0;

    public override bool HasRows => true;

    public override bool IsClosed => false;

    public override int RecordsAffected => -1;

    public override byte GetByte(int ordinal) => throw new NotSupportedException();

    public override char GetChar(int ordinal) => throw new NotSupportedException();

    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();

    public override string GetDataTypeName(int ordinal) => throw new NotSupportedException();

    public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();

    public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();

    public override double GetDouble(int ordinal) => throw new NotSupportedException();

    public override IEnumerator GetEnumerator() => throw new NotSupportedException();

    public override float GetFloat(int ordinal) => throw new NotSupportedException();

    public override Guid GetGuid(int ordinal) => throw new NotSupportedException();

    public override short GetInt16(int ordinal) => throw new NotSupportedException();

    public override int GetInt32(int ordinal) => throw new NotSupportedException();

    public override string GetName(int ordinal) => throw new NotSupportedException();

    public override int GetOrdinal(string name) => throw new NotSupportedException();

    public override object GetValue(int ordinal) => throw new NotSupportedException();

    public override int GetValues(object[] values) => throw new NotSupportedException();

    public override bool NextResult() => false;

    public override bool Read() => true;
}
