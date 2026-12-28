using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using EccentricWare.Web3.Auditing.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace EccentricWare.Web3.Auditing.Benchmarks.ReadPath;

/// <summary>A factory that builds a context at every call, the shape a host has without context pooling.</summary>
internal sealed class UnpooledFactory(DbContextOptions<BenchContext> options) : IDbContextFactory<BenchContext>
{
    public BenchContext CreateDbContext() => new(options);
}

internal static class ReadPathDatabase
{
    internal static readonly DateTimeOffset Base = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>The durable fixture of the tests with its CPU limit; <c>AUDITING_BENCH_CPUSET</c> pins the container.</summary>
    internal static Task<PostgresServer> StartServerAsync(CancellationToken cancellationToken) =>
        PostgresServer.StartAsync(durable: true, PostgresServer.CpuLimit, Environment.GetEnvironmentVariable("AUDITING_BENCH_CPUSET"), cancellationToken);

    internal static string Script() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "web3_audit_events.v1.sql"));

    /// <summary>One new database holding the table as the checked-in script creates it.</summary>
    internal static async Task CreateAsync(PostgresServer server, string database, CancellationToken cancellationToken)
    {
        await server.ExecuteAsync("postgres", "CREATE DATABASE " + database, cancellationToken);
        await ApplyScriptAsync(server, database, cancellationToken);
    }

    internal static async Task ApplyScriptAsync(PostgresServer server, string database, CancellationToken cancellationToken)
    {
        if (await server.PsqlAsync(database, Script(), cancellationToken) != 0)
        {
            throw new InvalidOperationException("The schema script failed.");
        }
    }

    internal static DbContextOptions<BenchContext> Options(string connectionString) =>
        new DbContextOptionsBuilder<BenchContext>().UseNpgsql(connectionString).Options;

    internal static PooledDbContextFactory<BenchContext> Pooled(string connectionString) => new(Options(connectionString));

    /// <summary>
    /// Loads the events with <c>COPY</c>. Each row is the one the package stages for the event, so the record and the columns are
    /// what a writer would have stored, without one save per row.
    /// </summary>
    internal static async Task CopyAsync(string connectionString, IEnumerable<Web3AuditEvent> events, CancellationToken cancellationToken)
    {
        await using BenchContext context = new(Options(connectionString));
        await using NpgsqlConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using NpgsqlBinaryImporter copy = await connection.BeginBinaryImportAsync(
            "COPY web3_audit_events (scope, event_id, producer, operation_id, item_ordinal, attempt_id, kind, observed_at_ms, parent_event_id, disposition, outcome, action_withheld, content_fingerprint, schema_version, record) FROM STDIN (FORMAT BINARY)",
            cancellationToken);
        copy.Timeout = TimeSpan.FromMinutes(30);
        foreach (Web3AuditEvent entry in events)
        {
            context.StageWeb3Audit(entry);
            Web3AuditRecord row = context.ChangeTracker.Entries<Web3AuditRecord>().Single().Entity;
            context.ChangeTracker.Clear();

            await copy.StartRowAsync(cancellationToken);
            await copy.WriteAsync(row.Scope, NpgsqlDbType.Varchar, cancellationToken);
            await copy.WriteAsync(row.EventId, NpgsqlDbType.Varchar, cancellationToken);
            await copy.WriteAsync(row.Producer, NpgsqlDbType.Varchar, cancellationToken);
            await copy.WriteAsync(row.OperationId, NpgsqlDbType.Varchar, cancellationToken);
            await copy.WriteAsync(row.ItemOrdinal, NpgsqlDbType.Integer, cancellationToken);
            await copy.WriteAsync(row.AttemptId, NpgsqlDbType.Varchar, cancellationToken);
            await copy.WriteAsync(row.Kind, NpgsqlDbType.Varchar, cancellationToken);
            await copy.WriteAsync(row.ObservedAtUnixMilliseconds, NpgsqlDbType.Bigint, cancellationToken);
            await WriteTextAsync(copy, row.ParentEventId, cancellationToken);
            await WriteTextAsync(copy, row.Disposition, cancellationToken);
            await WriteTextAsync(copy, row.Outcome, cancellationToken);
            await copy.WriteAsync(row.ActionWithheld, NpgsqlDbType.Boolean, cancellationToken);
            await copy.WriteAsync(row.ContentFingerprint, NpgsqlDbType.Char, cancellationToken);
            await copy.WriteAsync(row.SchemaVersion, NpgsqlDbType.Integer, cancellationToken);
            await copy.WriteAsync(row.Record, NpgsqlDbType.Text, cancellationToken);
        }

        await copy.CompleteAsync(cancellationToken);
    }

    private static Task WriteTextAsync(NpgsqlBinaryImporter copy, string? value, CancellationToken cancellationToken) =>
        value is null ? copy.WriteNullAsync(cancellationToken) : copy.WriteAsync(value, NpgsqlDbType.Varchar, cancellationToken);
}
