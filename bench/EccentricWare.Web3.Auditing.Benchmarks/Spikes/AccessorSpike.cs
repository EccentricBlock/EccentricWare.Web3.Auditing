// Spike code (see Harness.cs): what one data reader accessor allocates per value, over 1,000 rows of a 12-character text column.
using System.Data;
using Npgsql;

namespace EccentricWare.Web3.Auditing.Benchmarks.Spikes;

internal static class AccessorSpike
{
    public static async Task RunAsync(Output output, string connectionString, CancellationToken ct)
    {
        await using NpgsqlDataSource source = NpgsqlDataSource.Create(connectionString);
        const int Rows = 1000;
        const string Sql = "SELECT 'evt-' || lpad(g::text, 8, '0') FROM generate_series(1, 1000) g";
        char[] chars = new char[128];
        byte[] bytes = new byte[128];

        (string Name, Action<NpgsqlDataReader>? Read)[] cases =
        [
            ("read_only", null),
            ("GetString", r => GC.KeepAlive(r.GetString(0))),
            ("GetChars", r => r.GetChars(0, 0, chars, 0, chars.Length)),
            ("GetBytes", r => r.GetBytes(0, 0, bytes, 0, bytes.Length)),
            ("GetFieldValue_bytes", r => GC.KeepAlive(r.GetFieldValue<byte[]>(0))),
            ("GetStream", r => { using Stream s = r.GetStream(0); _ = s.Read(bytes); }),
        ];
        foreach (CommandBehavior behaviour in new[] { CommandBehavior.SequentialAccess, CommandBehavior.Default })
        {
            foreach ((string name, Action<NpgsqlDataReader>? read) in cases)
            {
                Sample sample = await Harness.MeasureAsync(async _ =>
                {
                    await using NpgsqlCommand command = source.CreateCommand(Sql);
                    await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(behaviour, ct);
                    int count = 0;
                    while (await reader.ReadAsync(ct))
                    {
                        read?.Invoke(reader);
                        count++;
                    }

                    if (count != Rows)
                    {
                        throw new InvalidOperationException("rows " + count);
                    }
                }, 30, 5, 30);
                output.Line($"accessor behaviour={behaviour} accessor={name} rows={Rows} {sample}");
            }
        }
    }
}
