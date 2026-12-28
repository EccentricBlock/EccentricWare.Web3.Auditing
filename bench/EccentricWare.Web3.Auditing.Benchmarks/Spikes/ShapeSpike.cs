// Spike code (see Harness.cs): the four result shapes of a time page.
using System.Buffers;
using System.Data;
using System.Data.Common;
using System.Text;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace EccentricWare.Web3.Auditing.Benchmarks.Spikes;

internal readonly record struct EfRow(
    string Scope, string EventId, string Producer, string OperationId, int ItemOrdinal, string AttemptId, string Kind,
    long ObservedAt, string? ParentEventId, string? Disposition, string? Outcome, bool ActionWithheld, string ContentFingerprint);

internal readonly record struct RawRow(
    string Scope, string EventId, string Producer, string OperationId, int ItemOrdinal, string AttemptId, Web3AuditEventKind Kind,
    long ObservedAt, string? ParentEventId, AuditDisposition Disposition, AuditObservedOutcome Outcome, bool ActionWithheld, string ContentFingerprint);

internal readonly record struct BufferRow(
    int Scope, int EventId, int Producer, int OperationId, int ItemOrdinal, int AttemptId, Web3AuditEventKind Kind,
    long ObservedAt, int Parent, AuditDisposition Disposition, AuditObservedOutcome Outcome, bool ActionWithheld, int Fingerprint, int End);

internal static class Shapes
{
    public const string PageSql =
        "SELECT scope, event_id, producer, operation_id, item_ordinal, attempt_id, kind, observed_at_ms, parent_event_id, disposition, "
        + "outcome, action_withheld, content_fingerprint FROM web3_audit_events WHERE scope = @s AND observed_at_ms >= @f AND "
        + "observed_at_ms < @t ORDER BY observed_at_ms, event_id LIMIT @n";

    public static readonly Func<SpikeContext, string, long, long, int, IAsyncEnumerable<EfRow>> Compiled =
        EF.CompileAsyncQuery((SpikeContext db, string scope, long from, long to, int take) => db.Set<Web3AuditRecord>().AsNoTracking()
            .Where(r => r.Scope == scope && r.ObservedAtUnixMilliseconds >= from && r.ObservedAtUnixMilliseconds < to)
            .OrderBy(r => r.ObservedAtUnixMilliseconds).ThenBy(r => r.EventId).Take(take)
            .Select(r => new EfRow(r.Scope, r.EventId, r.Producer, r.OperationId, r.ItemOrdinal, r.AttemptId, r.Kind, r.ObservedAtUnixMilliseconds,
                r.ParentEventId, r.Disposition, r.Outcome, r.ActionWithheld, r.ContentFingerprint)));

    public static IQueryable<EfRow> Linq(SpikeContext db, string scope, long from, long to, int take) => db.Set<Web3AuditRecord>().AsNoTracking()
        .Where(r => r.Scope == scope && r.ObservedAtUnixMilliseconds >= from && r.ObservedAtUnixMilliseconds < to)
        .OrderBy(r => r.ObservedAtUnixMilliseconds).ThenBy(r => r.EventId).Take(take)
        .Select(r => new EfRow(r.Scope, r.EventId, r.Producer, r.OperationId, r.ItemOrdinal, r.AttemptId, r.Kind, r.ObservedAtUnixMilliseconds,
            r.ParentEventId, r.Disposition, r.Outcome, r.ActionWithheld, r.ContentFingerprint));

    public static async Task<int> EfCompiledAsync(IDbContextFactory<SpikeContext> factory, string scope, long from, long to, int take)
    {
        await using SpikeContext db = factory.CreateDbContext();
        EfRow[] page = ArrayPool<EfRow>.Shared.Rent(take);
        int count = 0;
        await foreach (EfRow row in Compiled(db, scope, from, to, take))
        {
            page[count++] = row;
        }

        ArrayPool<EfRow>.Shared.Return(page, clearArray: true);
        return count;
    }

    public static async Task<int> EfLinqAsync(IDbContextFactory<SpikeContext> factory, string scope, long from, long to, int take)
    {
        await using SpikeContext db = factory.CreateDbContext();
        EfRow[] page = ArrayPool<EfRow>.Shared.Rent(take);
        int count = 0;
        await foreach (EfRow row in Linq(db, scope, from, to, take).AsAsyncEnumerable())
        {
            page[count++] = row;
        }

        ArrayPool<EfRow>.Shared.Return(page, clearArray: true);
        return count;
    }

    public static void Bind(DbCommand command, string name, object value)
    {
        DbParameter parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static DbCommand PageCommand(DbConnection connection, string scope, long from, long to, int take)
    {
        DbCommand command = connection.CreateCommand();
        command.CommandText = PageSql;
        command.CommandTimeout = 5;
        Bind(command, "@s", scope);
        Bind(command, "@f", from);
        Bind(command, "@t", to);
        Bind(command, "@n", take);
        return command;
    }

    private static Web3AuditEventKind Kind(ReadOnlySpan<char> name) => name switch
    {
        "verification" => Web3AuditEventKind.Verification,
        "decision" => Web3AuditEventKind.Decision,
        _ => Web3AuditEventKind.Outcome,
    };

    private static AuditDisposition Disposition(ReadOnlySpan<char> name) => name switch
    {
        "allow" => AuditDisposition.Allow,
        "deny" => AuditDisposition.Deny,
        "review" => AuditDisposition.Review,
        "unknown" => AuditDisposition.Unknown,
        _ => AuditDisposition.NotRun,
    };

    private static AuditObservedOutcome Outcome(ReadOnlySpan<char> name) => name switch
    {
        "notDispatched" => AuditObservedOutcome.NotDispatched,
        "succeeded" => AuditObservedOutcome.Succeeded,
        "failed" => AuditObservedOutcome.Failed,
        _ => AuditObservedOutcome.Unknown,
    };

    // Shape C. reuseScope: compare the returned scope in a scratch buffer and hand out the requested string instead of a new one.
    public static async Task<int> RawStringsAsync(IDbContextFactory<SpikeContext> factory, string scope, long from, long to, int take, bool charInterning, bool reuseScope)
    {
        await using SpikeContext db = factory.CreateDbContext();
        await db.Database.OpenConnectionAsync();
        await using DbCommand command = PageCommand(db.Database.GetDbConnection(), scope, from, to, take);
        await using DbDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        RawRow[] page = ArrayPool<RawRow>.Shared.Rent(take);
        char[] scratch = ArrayPool<char>.Shared.Rent(128);
        int count = 0;
        while (await reader.ReadAsync())
        {
            string rowScope;
            if (reuseScope)
            {
                int length = (int)reader.GetChars(0, 0, scratch, 0, 128);
                if (!scratch.AsSpan(0, length).SequenceEqual(scope))
                {
                    throw new InvalidOperationException("isolation");
                }

                rowScope = scope;
            }
            else
            {
                rowScope = reader.GetString(0);
                if (!string.Equals(rowScope, scope, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("isolation");
                }
            }

            string eventId = reader.GetString(1);
            string producer = reader.GetString(2);
            string operation = reader.GetString(3);
            int item = reader.GetInt32(4);
            string attempt = reader.GetString(5);
            Web3AuditEventKind kind = charInterning ? Kind(scratch.AsSpan(0, (int)reader.GetChars(6, 0, scratch, 0, 128))) : Kind(reader.GetString(6));
            long observed = reader.GetInt64(7);
            string? parent = await reader.IsDBNullAsync(8) ? null : reader.GetString(8);
            AuditDisposition disposition = await reader.IsDBNullAsync(9) ? AuditDisposition.None
                : charInterning ? Disposition(scratch.AsSpan(0, (int)reader.GetChars(9, 0, scratch, 0, 128))) : Disposition(reader.GetString(9));
            AuditObservedOutcome outcome = await reader.IsDBNullAsync(10) ? AuditObservedOutcome.None
                : charInterning ? Outcome(scratch.AsSpan(0, (int)reader.GetChars(10, 0, scratch, 0, 128))) : Outcome(reader.GetString(10));
            bool withheld = reader.GetBoolean(11);
            page[count++] = new RawRow(rowScope, eventId, producer, operation, item, attempt, kind, observed, parent, disposition, outcome, withheld, reader.GetString(12));
        }

        ArrayPool<char>.Shared.Return(scratch, clearArray: true);
        ArrayPool<RawRow>.Shared.Return(page, clearArray: true);
        return count;
    }

    // Shape D: identifiers as UTF-8 in one pooled buffer. viaGetBytes asks the provider for the bytes; otherwise the characters are
    // read into a scratch array and encoded.
    public static async Task<int> RawBufferAsync(IDbContextFactory<SpikeContext> factory, string scope, long from, long to, int take, bool viaGetBytes)
    {
        await using SpikeContext db = factory.CreateDbContext();
        await db.Database.OpenConnectionAsync();
        await using DbCommand command = PageCommand(db.Database.GetDbConnection(), scope, from, to, take);
        await using DbDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        BufferRow[] page = ArrayPool<BufferRow>.Shared.Rent(take);
        byte[] bytes = ArrayPool<byte>.Shared.Rent(take * 512);
        char[] scratch = ArrayPool<char>.Shared.Rent(128);
        int count = 0, at = 0;
        int Text(int ordinal)
        {
            int start = at;
            if (viaGetBytes)
            {
                at += (int)reader.GetBytes(ordinal, 0, bytes, at, 128);
            }
            else
            {
                int length = (int)reader.GetChars(ordinal, 0, scratch, 0, 128);
                at += Encoding.UTF8.GetBytes(scratch.AsSpan(0, length), bytes.AsSpan(at));
            }

            return start;
        }

        while (await reader.ReadAsync())
        {
            int rowScope = Text(0);
            int eventId = Text(1);
            int producer = Text(2);
            int operation = Text(3);
            int item = reader.GetInt32(4);
            int attempt = Text(5);
            Web3AuditEventKind kind = Kind(scratch.AsSpan(0, (int)reader.GetChars(6, 0, scratch, 0, 128)));
            long observed = reader.GetInt64(7);
            int parent = await reader.IsDBNullAsync(8) ? -1 : Text(8);
            AuditDisposition disposition = await reader.IsDBNullAsync(9) ? AuditDisposition.None : Disposition(scratch.AsSpan(0, (int)reader.GetChars(9, 0, scratch, 0, 128)));
            AuditObservedOutcome outcome = await reader.IsDBNullAsync(10) ? AuditObservedOutcome.None : Outcome(scratch.AsSpan(0, (int)reader.GetChars(10, 0, scratch, 0, 128)));
            bool withheld = reader.GetBoolean(11);
            int fingerprint = Text(12);
            page[count++] = new BufferRow(rowScope, eventId, producer, operation, item, attempt, kind, observed, parent, disposition, outcome, withheld, fingerprint, at);
        }

        ArrayPool<char>.Shared.Return(scratch, clearArray: true);
        ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
        ArrayPool<BufferRow>.Shared.Return(page, clearArray: true);
        return count;
    }

    // Shapes C and D again without SequentialAccess, reading UTF-8 bytes: the scope is compared as bytes and the requested string handed
    // out, the three closed vocabularies are matched as bytes, and in the buffered form every identifier stays in one pooled buffer.
    public static async Task<int> BytesAsync(IDbContextFactory<SpikeContext> factory, string scope, long from, long to, int take, bool buffered)
    {
        await using SpikeContext db = factory.CreateDbContext();
        await db.Database.OpenConnectionAsync();
        await using DbCommand command = PageCommand(db.Database.GetDbConnection(), scope, from, to, take);
        await using DbDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult);
        byte[] wanted = ArrayPool<byte>.Shared.Rent(256);
        int wantedLength = Encoding.UTF8.GetBytes(scope, wanted);
        byte[] name = ArrayPool<byte>.Shared.Rent(64);
        byte[] bytes = ArrayPool<byte>.Shared.Rent(buffered ? take * 512 : 256);
        RawRow[]? rows = buffered ? null : ArrayPool<RawRow>.Shared.Rent(take);
        BufferRow[]? views = buffered ? ArrayPool<BufferRow>.Shared.Rent(take) : null;
        int count = 0, at = 0;
        int Text(int ordinal)
        {
            int start = at;
            at += (int)reader.GetBytes(ordinal, 0, bytes, at, 256);
            return start;
        }

        ReadOnlySpan<byte> Name(int ordinal) => name.AsSpan(0, (int)reader.GetBytes(ordinal, 0, name, 0, name.Length));

        while (await reader.ReadAsync())
        {
            if (!buffered)
            {
                at = 0;
            }

            int scopeAt = at;
            int scopeLength = (int)reader.GetBytes(0, 0, bytes, at, 256);
            if (!bytes.AsSpan(scopeAt, scopeLength).SequenceEqual(wanted.AsSpan(0, wantedLength)))
            {
                throw new InvalidOperationException("isolation");
            }

            at += scopeLength;
            int item = reader.GetInt32(4);
            long observed = reader.GetInt64(7);
            bool withheld = reader.GetBoolean(11);
            if (buffered)
            {
                int eventId = Text(1), producer = Text(2), operation = Text(3), attempt = Text(5);
                Web3AuditEventKind kind = KindOf(Name(6));
                int parent = await reader.IsDBNullAsync(8) ? -1 : Text(8);
                AuditDisposition disposition = await reader.IsDBNullAsync(9) ? AuditDisposition.None : DispositionOf(Name(9));
                AuditObservedOutcome outcome = await reader.IsDBNullAsync(10) ? AuditObservedOutcome.None : OutcomeOf(Name(10));
                int fingerprint = Text(12);
                views![count++] = new BufferRow(scopeAt, eventId, producer, operation, item, attempt, kind, observed, parent, disposition, outcome, withheld, fingerprint, at);
            }
            else
            {
                string eventId = reader.GetString(1), producer = reader.GetString(2), operation = reader.GetString(3), attempt = reader.GetString(5);
                Web3AuditEventKind kind = KindOf(Name(6));
                string? parent = await reader.IsDBNullAsync(8) ? null : reader.GetString(8);
                AuditDisposition disposition = await reader.IsDBNullAsync(9) ? AuditDisposition.None : DispositionOf(Name(9));
                AuditObservedOutcome outcome = await reader.IsDBNullAsync(10) ? AuditObservedOutcome.None : OutcomeOf(Name(10));
                rows![count++] = new RawRow(scope, eventId, producer, operation, item, attempt, kind, observed, parent, disposition, outcome, withheld, reader.GetString(12));
            }
        }

        if (rows is not null)
        {
            ArrayPool<RawRow>.Shared.Return(rows, clearArray: true);
        }

        if (views is not null)
        {
            ArrayPool<BufferRow>.Shared.Return(views, clearArray: true);
        }

        ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
        ArrayPool<byte>.Shared.Return(name, clearArray: true);
        ArrayPool<byte>.Shared.Return(wanted, clearArray: true);
        return count;
    }

    internal static Web3AuditEventKind KindOf(ReadOnlySpan<byte> name) =>
        name.SequenceEqual("decision"u8) ? Web3AuditEventKind.Decision : name.SequenceEqual("verification"u8) ? Web3AuditEventKind.Verification : Web3AuditEventKind.Outcome;

    internal static AuditDisposition DispositionOf(ReadOnlySpan<byte> name) =>
        name.SequenceEqual("deny"u8) ? AuditDisposition.Deny : name.SequenceEqual("allow"u8) ? AuditDisposition.Allow : name.SequenceEqual("review"u8) ? AuditDisposition.Review : name.SequenceEqual("unknown"u8) ? AuditDisposition.Unknown : AuditDisposition.NotRun;

    internal static AuditObservedOutcome OutcomeOf(ReadOnlySpan<byte> name) =>
        name.SequenceEqual("succeeded"u8) ? AuditObservedOutcome.Succeeded : name.SequenceEqual("failed"u8) ? AuditObservedOutcome.Failed : name.SequenceEqual("notDispatched"u8) ? AuditObservedOutcome.NotDispatched : AuditObservedOutcome.Unknown;

    public static async Task RunAsync(Output output, string provider, IDbContextFactory<SpikeContext> fresh, IDbContextFactory<SpikeContext> pooled)
    {
        long from = SpikeData.Base.ToUnixTimeMilliseconds();
        long to = from + 1_000_000;
        bool postgres = provider == "postgres";
        foreach (int size in new[] { 1, 50, 1000 })
        {
            (int warmup, int perBatch) = size == 1000 ? (60, 40) : (300, 200);
            List<(string Name, Func<int, Task> Op)> shapes =
            [
                ("A_ef_compiled", _ => Check(EfCompiledAsync(fresh, "tenant-a", from, to, size), size)),
                ("A2_ef_linq", _ => Check(EfLinqAsync(fresh, "tenant-a", from, to, size), size)),
                ("B_ef_compiled_pooled", _ => Check(EfCompiledAsync(pooled, "tenant-a", from, to, size), size)),
                ("C_raw_strings", _ => Check(RawStringsAsync(fresh, "tenant-a", from, to, size, charInterning: postgres, reuseScope: false), size)),
                ("C_raw_strings_pooled", _ => Check(RawStringsAsync(pooled, "tenant-a", from, to, size, charInterning: postgres, reuseScope: false), size)),
            ];
            if (postgres)
            {
                shapes.Add(("C2_raw_reuse_scope", _ => Check(RawStringsAsync(fresh, "tenant-a", from, to, size, charInterning: true, reuseScope: true), size)));
                shapes.Add(("C3_raw_reuse_scope_pooled", _ => Check(RawStringsAsync(pooled, "tenant-a", from, to, size, charInterning: true, reuseScope: true), size)));
                shapes.Add(("D_raw_utf8_getchars", _ => Check(RawBufferAsync(fresh, "tenant-a", from, to, size, viaGetBytes: false), size)));
                shapes.Add(("D_raw_utf8_getchars_pooled", _ => Check(RawBufferAsync(pooled, "tenant-a", from, to, size, viaGetBytes: false), size)));
                shapes.Add(("D2_raw_utf8_getbytes", _ => Check(RawBufferAsync(fresh, "tenant-a", from, to, size, viaGetBytes: true), size)));
                shapes.Add(("C4_default_getstring_bytes_vocab", _ => Check(BytesAsync(fresh, "tenant-a", from, to, size, buffered: false), size)));
                shapes.Add(("C4_default_getstring_bytes_vocab_pooled", _ => Check(BytesAsync(pooled, "tenant-a", from, to, size, buffered: false), size)));
                shapes.Add(("D3_default_all_bytes", _ => Check(BytesAsync(fresh, "tenant-a", from, to, size, buffered: true), size)));
                shapes.Add(("D3_default_all_bytes_pooled", _ => Check(BytesAsync(pooled, "tenant-a", from, to, size, buffered: true), size)));
            }
            else
            {
                shapes.Add(("D_raw_utf8_getchars", _ => Check(RawBufferAsync(fresh, "tenant-a", from, to, size, viaGetBytes: false), size)));
                shapes.Add(("D2_raw_utf8_getbytes", _ => Check(RawBufferAsync(fresh, "tenant-a", from, to, size, viaGetBytes: true), size)));
            }

            foreach ((string name, Func<int, Task> op) in shapes)
            {
                try
                {
                    Sample sample = await Harness.MeasureAsync(op, warmup, 5, perBatch);
                    output.Line($"provider={provider} rows={size} shape={name} {sample}");
                }
#pragma warning disable CA1031 // A shape a provider does not support is a finding, not a crash of the spike.
                catch (Exception e)
#pragma warning restore CA1031
                {
                    output.Line($"provider={provider} rows={size} shape={name} unsupported={e.GetType().Name}");
                }
            }
        }
    }

    private static async Task Check(Task<int> read, int expected)
    {
        int count = await read;
        if (count != expected)
        {
            throw new InvalidOperationException($"expected {expected} rows, read {count}");
        }
    }
}
