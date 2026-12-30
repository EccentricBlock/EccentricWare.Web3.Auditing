using System.Data.Common;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Sqlite.Infrastructure.Internal;
using Microsoft.EntityFrameworkCore.Storage;

namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>A business table beside the audit table, so a test can stage an audit row and a business row in one save.</summary>
internal sealed class BusinessRow
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;
}

/// <summary>
/// A host's context for the tests: the package defines none. It maps the audit table with <c>AddWeb3Auditing</c> and adds one
/// business table. The schema is created by test code only (<see cref="SqliteFile.CreateSchema"/>), never by the package.
/// </summary>
internal sealed class AuditTestContext(DbContextOptions<AuditTestContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<BusinessRow>().ToTable("business_rows");
        modelBuilder.AddWeb3Auditing();
    }
}

/// <summary>
/// A host's context that answers a save itself: its <c>SaveChangesAsync</c> reports no row written, and calls the base, which
/// stores the rows, only when <paramref name="stores"/> is set. The writer reaches it through either overload.
/// </summary>
internal sealed class ReportsNoRowContext(DbContextOptions<ReportsNoRowContext> options, bool stores) : DbContext(options)
{
    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        if (stores)
        {
            await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }

        return 0;
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.AddWeb3Auditing();
}

internal sealed class ReportsNoRowFactory(DbContextOptions<ReportsNoRowContext> options, bool stores) : IDbContextFactory<ReportsNoRowContext>
{
    public ReportsNoRowContext CreateDbContext() => new(options, stores);
}

/// <summary>A context whose model does not call <c>AddWeb3Auditing</c>: the misconfiguration the writer must reject loudly.</summary>
internal sealed class UnmappedContext(DbContextOptions<UnmappedContext> options) : DbContext(options);

/// <summary>Sets pragmas on every connection the context opens, so a test can choose <c>synchronous</c> and the journal mode.</summary>
internal sealed class PragmaInterceptor(params string[] pragmas) : DbConnectionInterceptor
{
    private int _opens;

    /// <summary>When set, the pragmas apply only to the first connection that opens, which is the writer's own.</summary>
    public bool FirstConnectionOnly { get; init; }

    /// <summary>How many connections opened.</summary>
    public int Opens => Volatile.Read(ref _opens);

    /// <summary>Runs on every open, before the pragmas. It may throw, to make the open fail after the file was reached.</summary>
    public Action<DbConnection>? OnOpened { get; set; }

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) => Apply(connection);

    public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Apply(connection);
        return Task.CompletedTask;
    }

    private void Apply(DbConnection connection)
    {
        int number = Interlocked.Increment(ref _opens);
        OnOpened?.Invoke(connection);
        if (FirstConnectionOnly && number > 1)
        {
            return;
        }

        foreach (string pragma in pragmas)
        {
            using DbCommand command = connection.CreateCommand();
            command.CommandText = "PRAGMA " + pragma;
            command.ExecuteNonQuery();
        }
    }
}

/// <summary>
/// Intercepts commands by their text. A test sets <see cref="OnExecuting"/> to fail a command before it reaches the database, to
/// block it, or to cancel a token while it starts. A command is identified by whether it starts with <c>INSERT</c> or <c>SELECT</c>.
/// </summary>
internal sealed class CommandScript : DbCommandInterceptor
{
    private int _inserts;
    private int _selects;

    public int Inserts => Volatile.Read(ref _inserts);

    public int Selects => Volatile.Read(ref _selects);

    /// <summary>The command timeout, in seconds, that EF Core set on the last INSERT (-1 before any).</summary>
    public int InsertTimeoutSeconds { get; private set; } = -1;

    /// <summary>The command timeout, in seconds, that EF Core set on the last SELECT (-1 before any).</summary>
    public int SelectTimeoutSeconds { get; private set; } = -1;

    /// <summary>The text of the last SELECT.</summary>
    public string? SelectText { get; private set; }

    /// <summary>Runs before a command executes. It receives the command text. It may throw (the command then never runs) or await.</summary>
    public Func<string, CancellationToken, Task>? OnExecuting { get; set; }

    /// <summary>
    /// Runs after a command has executed, still inside EF Core's call. A throw here loses the acknowledgement of a command whose
    /// effect is already in the database: a single-row save has no explicit transaction, so the row is committed by then. With
    /// <c>StrictDurabilityCheck</c> on PostgreSQL the writer's transaction is still open, and a throw here rolls the row back.
    /// </summary>
    public Func<string, CancellationToken, Task>? OnExecuted { get; set; }

    private async Task Run(DbCommand command, CancellationToken token)
    {
        string text = command.CommandText;
        if (text.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase))
        {
            InsertTimeoutSeconds = command.CommandTimeout;
            Interlocked.Increment(ref _inserts);
        }
        else if (text.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
        {
            SelectTimeoutSeconds = command.CommandTimeout;
            SelectText = text;
            Interlocked.Increment(ref _selects);
        }

        Func<string, CancellationToken, Task>? hook = OnExecuting;
        if (hook is not null)
        {
            await hook(text, token);
        }
    }

    private async Task Ran(DbCommand command, CancellationToken token)
    {
        Func<string, CancellationToken, Task>? hook = OnExecuted;
        if (hook is not null)
        {
            await hook(command.CommandText, token);
        }
    }

    public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
    {
        await Ran(command, cancellationToken);
        return result;
    }

    public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        await Ran(command, cancellationToken);
        return result;
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        await Run(command, cancellationToken);
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await Run(command, cancellationToken);
        return result;
    }

    public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        await Run(command, cancellationToken);
        return result;
    }
}

/// <summary>Counts the transactions EF Core starts, so a test can prove that a single-row save uses none of its own.</summary>
internal sealed class TransactionCounter : DbTransactionInterceptor
{
    private int _started;

    public int Started => Volatile.Read(ref _started);

    public override InterceptionResult<DbTransaction> TransactionStarting(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result)
    {
        Interlocked.Increment(ref _started);
        return result;
    }

    public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _started);
        return ValueTask.FromResult(result);
    }
}

/// <summary>A host's interceptor that adds a row of its own to every save, as an outbox does.</summary>
internal sealed class AddsABusinessRow : SaveChangesInterceptor
{
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        eventData.Context!.Add(new BusinessRow { Id = 1, Name = "outbox" });
        return ValueTask.FromResult(result);
    }
}

/// <summary>The factory the writer uses. It counts creations and can refuse some, so a test can prove that the database was not touched.</summary>
internal sealed class TestContextFactory(Action<DbContextOptionsBuilder<AuditTestContext>> configure) : IDbContextFactory<AuditTestContext>
{
    private int _creates;

    /// <summary>How many contexts were created, including the resolution read's.</summary>
    public int Creates => Volatile.Read(ref _creates);

    /// <summary>Given the 1-based number of a creation, returns an exception to throw instead of creating the context.</summary>
    public Func<int, Exception?>? FailCreate { get; set; }

    /// <summary>Runs on each new context, after it is created, so a test can open a transaction on it.</summary>
    public Action<AuditTestContext>? OnCreated { get; set; }

    public AuditTestContext CreateDbContext()
    {
        int number = Interlocked.Increment(ref _creates);
        Exception? fault = FailCreate?.Invoke(number);
        if (fault is not null)
        {
            throw fault;
        }

        DbContextOptionsBuilder<AuditTestContext> builder = new();
        configure(builder);
        AuditTestContext context = new(builder.Options);
        OnCreated?.Invoke(context);
        return context;
    }
}

/// <summary>
/// A SQLite connection whose raw commands (the ones created with <c>connection.CreateCommand()</c>, which no EF Core interceptor
/// sees) throw when their text is in <see cref="FailOn"/>. It lets a test fail exactly one of the writer's durability PRAGMAs
/// while the others succeed, which a real database cannot do. EF Core's own commands are unaffected: none of them is a PRAGMA.
/// </summary>
internal sealed class PragmaFailingConnection(string connectionString, params string[] failOn) : SqliteConnection(connectionString)
{
    /// <summary>The exact command texts that throw instead of running.</summary>
    public string[] FailOn { get; } = failOn;

    protected override DbCommand CreateDbCommand()
    {
        SqliteCommand inner = (SqliteCommand)base.CreateDbCommand();
        return new FailingCommand(this, inner);
    }

    // A command that is created by the connection, so it carries the connection's transaction and timeout like the real one.
    private sealed class FailingCommand : SqliteCommand
    {
        private readonly PragmaFailingConnection _owner;

        public FailingCommand(PragmaFailingConnection owner, SqliteCommand template)
        {
            _owner = owner;
            Connection = owner;
            CommandTimeout = template.CommandTimeout;
            Transaction = template.Transaction;
            template.Dispose();
        }

        private void ThrowIfListed()
        {
            if (Array.Exists(_owner.FailOn, text => string.Equals(text, CommandText, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("injected: " + CommandText + " failed");
            }
        }

        public override object? ExecuteScalar()
        {
            ThrowIfListed();
            return base.ExecuteScalar();
        }

        protected override DbDataReader ExecuteDbDataReader(System.Data.CommandBehavior behavior)
        {
            ThrowIfListed();
            return base.ExecuteDbDataReader(behavior);
        }

        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(System.Data.CommandBehavior behavior, CancellationToken cancellationToken)
        {
            ThrowIfListed();
            return base.ExecuteDbDataReaderAsync(behavior, cancellationToken);
        }
    }
}

/// <summary>
/// An EF Core provider that is not SQLite, as far as the writer can tell: the real SQLite provider with another name. The writer
/// decides by provider name only, so this tests the "another provider" branch against a real database, with no package beyond the
/// approved pins.
/// </summary>
internal sealed class RenamedProvider(DatabaseProviderDependencies dependencies) : DatabaseProvider<SqliteOptionsExtension>(dependencies)
{
    public const string Name_ = "Test.NotSqlite";

    public override string Name => Name_;
}

/// <summary>
/// A SQLite database file in a temporary directory, with the schema created by test code. Disposing it clears the connection pool and
/// deletes the directory, including <c>-wal</c> and <c>-shm</c> files. Create it in a <c>using</c> declaration.
/// </summary>
internal sealed class SqliteFile : IDisposable
{
    private readonly TempDirectory _directory = new();

    public SqliteFile()
    {
        Path = _directory.Combine("audit.db");
        ConnectionString = new SqliteConnectionStringBuilder { DataSource = Path, Pooling = false }.ToString();
    }

    public string Path { get; }

    public string ConnectionString { get; }

    /// <summary>A factory over this file. <paramref name="configure"/> adds interceptors or replaces services after the provider is set.</summary>
    public TestContextFactory NewFactory(Action<DbContextOptionsBuilder<AuditTestContext>>? configure = null) => new(builder =>
    {
        builder.UseSqlite(ConnectionString);
        configure?.Invoke(builder);
    });

    /// <summary>Creates the tables with <c>EnsureCreated</c>, which is for tests only: the package never calls it.</summary>
    public SqliteFile CreateSchema()
    {
        using AuditTestContext context = NewFactory().CreateDbContext();
        context.Database.EnsureCreated();
        return this;
    }

    /// <summary>Every stored canonical record for a key, read on a plain connection.</summary>
    public List<string> Records(string scope, string eventId) => Query(
        "SELECT record FROM web3_audit_events WHERE scope = $s AND event_id = $e",
        c =>
        {
            c.Parameters.AddWithValue("$s", scope);
            c.Parameters.AddWithValue("$e", eventId);
        });

    /// <summary>One stored row as column name to value, read on a plain connection. Null values are <see cref="DBNull"/>.</summary>
    public Dictionary<string, object> Row(string scope, string eventId)
    {
        using SqliteConnection connection = new(ConnectionString);
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM web3_audit_events WHERE scope = $s AND event_id = $e";
        command.Parameters.AddWithValue("$s", scope);
        command.Parameters.AddWithValue("$e", eventId);
        using SqliteDataReader reader = command.ExecuteReader();
        Assert.IsTrue(reader.Read(), "no such row");
        Dictionary<string, object> row = [];
        for (int i = 0; i < reader.FieldCount; i++)
        {
            row[reader.GetName(i)] = reader.GetValue(i);
        }

        return row;
    }

    public long RowCount() => long.Parse(Query("SELECT COUNT(*) FROM web3_audit_events", _ => { })[0], System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Runs one statement on a plain connection (for example to pre-insert a row or hold a lock).</summary>
    public void Execute(string sql, Action<SqliteCommand>? parameters = null)
    {
        using SqliteConnection connection = new(ConnectionString);
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        parameters?.Invoke(command);
        command.ExecuteNonQuery();
    }

    private List<string> Query(string sql, Action<SqliteCommand> parameters)
    {
        using SqliteConnection connection = new(ConnectionString);
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        parameters(command);
        using SqliteDataReader reader = command.ExecuteReader();
        List<string> values = [];
        while (reader.Read())
        {
            values.Add(Convert.ToString(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture)!);
        }

        return values;
    }

    public void Dispose()
    {
        // Pooling is off for these connections, but another test or a pooled connection string must not keep the file open.
        SqliteConnection.ClearAllPools();
        _directory.Dispose();
    }
}

/// <summary>Suppresses the INSERT of a save and answers it with an empty result, so that nothing reaches the database.</summary>
internal sealed class SuppressesTheInsert : DbCommandInterceptor
{
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(command.CommandText.StartsWith("INSERT", StringComparison.Ordinal)
            ? InterceptionResult<DbDataReader>.SuppressWithResult(new System.Data.DataTable().CreateDataReader())
            : result);
}
