using System.Data;
using System.Data.Common;
using System.Globalization;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>
/// One database holding the audit table as the checked-in script creates it, for the read tests of one provider. A test uses
/// <see cref="Scope"/> and scopes that start with it, so that PostgreSQL tests of one class can share a database.
/// </summary>
internal abstract class ReadHost : IAsyncDisposable
{
    public abstract string Scope { get; }

    public abstract bool IsPostgres { get; }

    /// <summary>A factory over the database. <paramref name="configure"/> adds interceptors.</summary>
    public abstract TestContextFactory NewFactory(Action<DbContextOptionsBuilder<AuditTestContext>>? configure = null);

    public static EfAuditReader<AuditTestContext> Reader(IDbContextFactory<AuditTestContext> factory, EfAuditReaderOptions? options = null) =>
        new(factory, options ?? new EfAuditReaderOptions());

    public EfAuditReader<AuditTestContext> Reader(EfAuditReaderOptions? options = null) => Reader(NewFactory(), options);

    /// <summary>A plain open connection outside any pool the readers use.</summary>
    public abstract Task<DbConnection> OpenAsync(CancellationToken cancellationToken);

    /// <summary>Stores the events as the writer's rows.</summary>
    public async Task SeedAsync(IEnumerable<Web3AuditEvent> events, CancellationToken cancellationToken)
    {
        foreach (Web3AuditEvent[] batch in events.Chunk(500))
        {
            await using AuditTestContext context = NewFactory().CreateDbContext();
            foreach (Web3AuditEvent entry in batch)
            {
                context.StageWeb3Audit(entry);
            }

            await context.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>Runs one statement with named parameters and returns the number of rows changed.</summary>
    public async Task<int> ExecuteAsync(string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        await using DbConnection connection = await OpenAsync(cancellationToken);
        await using DbCommand command = Command(connection, sql, parameters);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<object?> ScalarAsync(string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        await using DbConnection connection = await OpenAsync(cancellationToken);
        await using DbCommand command = Command(connection, sql, parameters);
        return await command.ExecuteScalarAsync(cancellationToken);
    }

    /// <summary>Overwrites one column of one stored row, as someone with update rights on the table could.</summary>
    public async Task TamperAsync(string scope, string eventId, string column, object? value, CancellationToken cancellationToken) =>
        Assert.AreEqual(1, await ExecuteAsync(
            $"UPDATE web3_audit_events SET {column} = @value WHERE scope = @scope AND event_id = @id",
            cancellationToken, ("@value", value), ("@scope", scope), ("@id", eventId)));

    private static DbCommand Command(DbConnection connection, string sql, (string Name, object? Value)[] parameters)
    {
        DbCommand command = connection.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters)
        {
            DbParameter parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }

        return command;
    }

    public abstract ValueTask DisposeAsync();
}

internal sealed class SqliteReadHost : ReadHost
{
    private readonly SqliteFile _file = new();

    public SqliteReadHost(Func<string, string>? script = null)
    {
        string sql = AuditSqlScripts.Read(AuditSqlScripts.SqlitePath);
        AuditSqlScripts.ApplyToSqlite(_file.ConnectionString, script is null ? sql : script(sql));
    }

    public override string Scope => "tenant-a";

    public override bool IsPostgres => false;

    public string ConnectionString => _file.ConnectionString;

    public override TestContextFactory NewFactory(Action<DbContextOptionsBuilder<AuditTestContext>>? configure = null) => _file.NewFactory(configure);

    public override async Task<DbConnection> OpenAsync(CancellationToken cancellationToken)
    {
        SqliteConnection connection = new(_file.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    public override ValueTask DisposeAsync()
    {
        _file.Dispose();
        return ValueTask.CompletedTask;
    }
}

internal sealed class PostgresReadHost(PostgresScope pg, string connectionString) : ReadHost
{
    public static async Task<PostgresReadHost> CreateAsync(Type testClass, CancellationToken cancellationToken, int maxPoolSize = 40)
    {
        PostgresScope pg = await PostgresFixture.Durable.ScopeAsync(testClass, cancellationToken, maxPoolSize);

        // How long Npgsql waits for the server to answer a cancel before it breaks the connection. A slow machine must not decide
        // what a test of cancelled reads finds in the pool.
        NpgsqlConnectionStringBuilder settings = new(pg.ConnectionString) { CancellationTimeout = 30_000 };
        return new PostgresReadHost(pg, settings.ConnectionString);
    }

    public PostgresScope Pg => pg;

    public override string Scope => pg.Scope;

    public override bool IsPostgres => true;

    public override TestContextFactory NewFactory(Action<DbContextOptionsBuilder<AuditTestContext>>? configure = null) => PostgresScope.NewFactory(connectionString, configure);

    public override async Task<DbConnection> OpenAsync(CancellationToken cancellationToken)
    {
        NpgsqlConnection connection = new(new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false, ApplicationName = "test" }.ConnectionString);

        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    public override async ValueTask DisposeAsync()
    {
        // This host's connection string names a pool of its own, beside the scope's.
        await using (NpgsqlConnection own = new(connectionString))
        {
            NpgsqlConnection.ClearPool(own);
        }

        await pg.DisposeAsync();
    }
}

/// <summary>What one raw command of the reader looked like when it ran.</summary>
internal sealed record RanCommand(string Text, int TimeoutSeconds, IReadOnlyDictionary<string, object> Parameters);

/// <summary>
/// A SQLite connection that records the commands created on it, which no EF Core interceptor sees, and can run a hook before one
/// executes. EF Core's own commands on the same connection are recorded too.
/// </summary>
internal sealed class RecordingSqliteConnection(string connectionString) : SqliteConnection(connectionString)
{
    public List<RanCommand> Ran { get; } = [];

    /// <summary>Runs before a command executes. It may throw or await.</summary>
    public Func<CancellationToken, Task>? OnExecuting { get; set; }

    protected override DbCommand CreateDbCommand()
    {
        SqliteCommand template = (SqliteCommand)base.CreateDbCommand();
        RecordingCommand command = new(this) { CommandTimeout = template.CommandTimeout, Transaction = template.Transaction };
        template.Dispose();
        return command;
    }

    private sealed class RecordingCommand : SqliteCommand
    {
        private readonly RecordingSqliteConnection _owner;

        public RecordingCommand(RecordingSqliteConnection owner)
        {
            _owner = owner;
            Connection = owner;
        }

        protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
        {
            _owner.Ran.Add(new RanCommand(
                CommandText,
                CommandTimeout,
                Parameters.Cast<SqliteParameter>().ToDictionary(p => p.ParameterName, p => p.Value!, StringComparer.Ordinal)));
            if (_owner.OnExecuting is { } hook)
            {
                await hook(cancellationToken);
            }

            return await base.ExecuteDbDataReaderAsync(behavior, cancellationToken);
        }
    }
}

/// <summary>Drains a walk: every page of a query until <c>NextCursor</c> is null.</summary>
internal static class Walk
{
    public static async Task<List<string>> RowsAsync(Func<string?, ValueTask<AuditRowPage>> read, int pageSize)
    {
        List<string> ids = [];
        string? cursor = null;
        for (int pages = 0; ; pages++)
        {
            Assert.IsLessThan(10_000, pages, "the walk does not end");
            using AuditRowPage page = await read(cursor);
            Assert.AreEqual(AuditReadStatus.Success, page.Status);
            Assert.IsLessThanOrEqualTo(pageSize, page.Count);
            Assert.AreEqual(page.HasMore, page.NextCursor is not null);
            Assert.IsTrue(page.Count == pageSize || !page.HasMore, "only a full page has more");
            for (int i = 0; i < page.Count; i++)
            {
                ids.Add(page[i].GetEventId());
            }

            if (!page.HasMore)
            {
                return ids;
            }

            cursor = page.NextCursor;
        }
    }

    public static async Task<List<Web3AuditEvent>> EventsAsync(Func<string?, ValueTask<AuditEventPage>> read, int pageSize)
    {
        List<Web3AuditEvent> events = [];
        string? cursor = null;
        for (int pages = 0; ; pages++)
        {
            Assert.IsLessThan(10_000, pages, "the walk does not end");
            AuditEventPage page = await read(cursor);
            Assert.AreEqual(AuditReadStatus.Success, page.Status);
            Assert.IsLessThanOrEqualTo(pageSize, page.Events.Length);
            Assert.IsTrue(page.Events.Length == pageSize || !page.HasMore, "only a full page has more");
            events.AddRange(page.Events);
            if (!page.HasMore)
            {
                return events;
            }

            cursor = page.NextCursor;
        }
    }
}

/// <summary>Events for the read tests: times are offsets from <see cref="EventSpec.Observed"/> in milliseconds.</summary>
internal static class ReadEvents
{
    public static DateTimeOffset At(long milliseconds) => EventSpec.Observed.AddMilliseconds(milliseconds);

    public static Web3AuditEvent Decision(
        string scope,
        string eventId,
        long at = 0,
        string operationId = "op-1",
        int item = 0,
        string? parent = null) =>
        new(
            Web3AuditEventKind.Decision, scope, "security.engine", eventId, operationId, item, "attempt-1", At(at),
            parentEventId: parent, disposition: AuditDisposition.Deny, actionWithheld: true, findingCodes: ["CODE_1"]);

    public static string Id(int number) => "evt-" + number.ToString("D6", CultureInfo.InvariantCulture);
}

/// <summary>A refused page has a status and no result: reading what it says of results throws, so no test can mistake it for empty.</summary>
internal static class PageAssert
{
    public static void Refused(AuditReadStatus expected, AuditRowPage page, string what = "")
    {
        Assert.AreEqual(expected, page.Status, what);
        Assert.ThrowsExactly<InvalidOperationException>(() => page.Count, what);
    }

    public static void Refused(AuditReadStatus expected, AuditEventPage page, string what = "")
    {
        Assert.AreEqual(expected, page.Status, what);
        Assert.ThrowsExactly<InvalidOperationException>(() => page.Events, what);
    }
}
