using System.Collections.Concurrent;
using System.ComponentModel;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>
/// The two PostgreSQL fixtures of the tests, over <see cref="PostgresServer"/>. <see cref="Durable"/> is the only one a claim about
/// receipts or durability may rest on; <see cref="Fast"/> keeps the module's non-durable settings. A container starts on the first use of
/// its fixture, at most one per fixture per test run, and the assembly cleanup removes it. Each test class gets a database of its own,
/// copied from a template whose audit table is the checked-in PostgreSQL script, so the writer is tested on the table the package's
/// migration helper creates, and each test a scope of its own (<see cref="PostgresScope"/>). A test that needs Docker fails without it
/// on GitHub Actions and is inconclusive elsewhere.
/// </summary>
internal sealed class PostgresFixture
{
    /// <summary>The category of the PostgreSQL tests in the default suite.</summary>
    internal const string Category = "Postgres";

    /// <summary>The category of the large tests, which run only with <see cref="HeavyVariable"/> set to 1.</summary>
    internal const string HeavyCategory = "PostgresHeavy";

    internal const string HeavyVariable = "AUDITING_PG_HEAVY";

    /// <summary>The test timeout in milliseconds. It leaves room for the first test of a run to pull the image and start a container.</summary>
    internal const int TestTimeout = 300_000;

    private const string Template = "audit_template";

    private static readonly Lazy<Task<string?>> DockerProblem = new(FindDockerProblemAsync);

    private readonly Lazy<Task<PostgresServer>> _server;
    private readonly Lazy<Task> _template;
    private readonly ConcurrentDictionary<Type, Lazy<Task<string>>> _databases = new();

    private PostgresFixture(bool durable)
    {
        // The start has a limit of its own: a test that times out while waiting must not leave a cancelled start cached for the others.
        _server = new(async () =>
        {
            using CancellationTokenSource limit = new(TimeSpan.FromMinutes(4));
            return await PostgresServer.StartAsync(durable, cpuLimit: null, cpuSet: null, limit.Token);
        });
        _template = new(CreateTemplateAsync);
    }

    public static PostgresFixture Durable { get; } = new(durable: true);

    public static PostgresFixture Fast { get; } = new(durable: false);

    /// <summary>Skips a large test unless <see cref="HeavyVariable"/> is 1.</summary>
    public static void RequireHeavy()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(HeavyVariable), "1", StringComparison.Ordinal))
        {
            Assert.Inconclusive($"Set {HeavyVariable}=1 to run the large PostgreSQL tests.");
        }
    }

    /// <summary>
    /// What a test does without a Docker daemon, with the value of GITHUB_ACTIONS passed in: a runner without Docker must not turn the
    /// PostgreSQL tests into skips.
    /// </summary>
    public static void RefuseWithoutDocker(string? githubActions, string problem)
    {
        string message = "The test needs a Docker daemon: " + problem;
        if (string.Equals(githubActions, "true", StringComparison.Ordinal))
        {
            Assert.Fail(message + " On GitHub Actions that is a failure, not a skip.");
        }

        Assert.Inconclusive(message);
    }

    /// <summary>The fixture's server, started if this is its first use.</summary>
    public async Task<PostgresServer> ServerAsync(CancellationToken cancellationToken)
    {
        if (await DockerProblem.Value is { } problem)
        {
            RefuseWithoutDocker(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), problem);
        }

        return await _server.Value.WaitAsync(cancellationToken);
    }

    /// <summary>A new scope in the database of <paramref name="testClass"/>, with a connection pool of its own.</summary>
    public async Task<PostgresScope> ScopeAsync(Type testClass, CancellationToken cancellationToken, int maxPoolSize = 20)
    {
        PostgresServer server = await ServerAsync(cancellationToken);
        string database = await _databases.GetOrAdd(testClass, type => new(() => CreateDatabaseAsync(type))).Value.WaitAsync(cancellationToken);
        return new PostgresScope(server, database, maxPoolSize);
    }

    /// <summary>A scope in a new database that holds no table, for a test that creates the schema itself.</summary>
    public async Task<PostgresScope> EmptyScopeAsync(CancellationToken cancellationToken)
    {
        PostgresServer server = await ServerAsync(cancellationToken);
        string name = "empty_" + Guid.NewGuid().ToString("N")[..16];
        await server.ExecuteAsync("postgres", "CREATE DATABASE " + name, cancellationToken);
        return new PostgresScope(server, name, maxPoolSize: 20);
    }

    /// <summary>Removes the containers that were started. Called once, by the assembly cleanup.</summary>
    public static async Task DisposeStartedAsync()
    {
        foreach (PostgresFixture fixture in new[] { Durable, Fast })
        {
            if (fixture._server is { IsValueCreated: true, Value.IsCompletedSuccessfully: true })
            {
                NpgsqlConnection.ClearAllPools();
                await (await fixture._server.Value).DisposeAsync();
            }
        }
    }

    // A database can be copied only while no session is connected to it, so the template is built without pooling and then left alone.
    private async Task CreateTemplateAsync()
    {
        PostgresServer server = await _server.Value;
        await server.ExecuteAsync("postgres", "CREATE DATABASE " + Template, CancellationToken.None);
        string connectionString = server.ConnectionString(Template, b => b.Pooling = false);
        DbContextOptions<AuditTestContext> options = new DbContextOptionsBuilder<AuditTestContext>().UseNpgsql(connectionString).Options;
        await using AuditTestContext context = new(options);

        // EnsureCreated makes the host's business table. The audit table it makes too is replaced by the checked-in script's.
        await context.Database.EnsureCreatedAsync();
        await server.ExecuteAsync(Template, "DROP TABLE web3_audit_events", CancellationToken.None);
        await AuditSqlScripts.ApplyToPostgresAsync(connectionString, AuditSqlScripts.Read(AuditSqlScripts.PostgresPath), CancellationToken.None);
    }

    private async Task<string> CreateDatabaseAsync(Type testClass)
    {
        await _template.Value;

        // An identifier has at most 63 bytes, and the class names are ASCII.
        string name = testClass.Name.ToLowerInvariant();
        name = name[..Math.Min(name.Length, 63)];
        await (await _server.Value).ExecuteAsync("postgres", $"CREATE DATABASE \"{name}\" TEMPLATE {Template}", CancellationToken.None);
        return name;
    }

    // The daemon is asked, not the CLI looked for: a CLI on the PATH says nothing about a daemon.
    private static async Task<string?> FindDockerProblemAsync()
    {
        try
        {
            (int exit, _, string error) = await TestProcess.RunAsync("docker", ["version", "--format", "{{.Server.Version}}"]);
            return exit == 0 ? null : "docker version failed: " + error.Trim();
        }
        catch (Win32Exception)
        {
            return "there is no docker command.";
        }
        catch (OperationCanceledException)
        {
            return "docker version did not answer.";
        }
    }
}

/// <summary>
/// What one test works with: a scope no other test uses, in its class's database, with a connection pool of its own whose application
/// name is the scope (which is how the test finds its own backends). Disposing it closes the pool. The connection string holds the
/// run's password: never put it in a message.
/// </summary>
internal sealed class PostgresScope : IAsyncDisposable
{
    private readonly PostgresServer _server;
    private readonly string _database;

    public PostgresScope(PostgresServer server, string database, int maxPoolSize)
    {
        _server = server;
        _database = database;
        Scope = "pg-" + Guid.NewGuid().ToString("N")[..16];
        ConnectionString = server.ConnectionString(database, b =>
        {
            b.ApplicationName = Scope;
            b.MaxPoolSize = maxPoolSize;
        });
    }

    public string Scope { get; }

    public string ConnectionString { get; }

    /// <summary>A valid decision in this scope.</summary>
    public Web3AuditEvent Event(int number) => TestEvents.Numbered(number, Scope);

    /// <summary>A factory over this scope's pool. <paramref name="configure"/> adds interceptors.</summary>
    public TestContextFactory NewFactory(Action<DbContextOptionsBuilder<AuditTestContext>>? configure = null) => NewFactory(ConnectionString, configure);

    /// <summary>A factory over another connection string, for example one with a short connection timeout.</summary>
    public static TestContextFactory NewFactory(string connectionString, Action<DbContextOptionsBuilder<AuditTestContext>>? configure = null) => new(builder =>
    {
        builder.UseNpgsql(connectionString);
        configure?.Invoke(builder);
    });

    /// <summary>The stored records of this scope by event ID, read on a connection outside the scope's pool.</summary>
    public async Task<Dictionary<string, string>> RecordsAsync(CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await OpenOutsideThePoolAsync(cancellationToken);
        await using NpgsqlCommand command = new("SELECT event_id, record FROM web3_audit_events WHERE scope = @scope", connection);
        command.Parameters.AddWithValue("scope", Scope);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        Dictionary<string, string> records = new(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
        {
            records.Add(reader.GetString(0), reader.GetString(1));
        }

        return records;
    }

    /// <summary>The rows of a catalogue query on this scope's database, one string per row.</summary>
    public Task<List<string>> QueryAsync(string sql, CancellationToken cancellationToken) => _server.QueryAsync(_database, sql, cancellationToken);

    /// <summary>Runs a script on this scope's database with the container's own <c>psql</c> and returns the exit code.</summary>
    public Task<long> PsqlAsync(string script, CancellationToken cancellationToken) => _server.PsqlAsync(_database, script, cancellationToken);

    /// <summary>
    /// Locks the audit table in a transaction of another connection until the result is disposed. <c>EXCLUSIVE</c> makes an INSERT wait
    /// and lets reads through; <c>ACCESS EXCLUSIVE</c> makes both wait.
    /// </summary>
    public async Task<IAsyncDisposable> LockTableAsync(string mode, CancellationToken cancellationToken)
    {
        NpgsqlConnection connection = await OpenOutsideThePoolAsync(cancellationToken);
        NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using NpgsqlCommand command = new($"LOCK TABLE web3_audit_events IN {mode} MODE", connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return new TableLock(connection);
    }

    /// <summary>
    /// Waits until a backend of this scope's pool waits for a lock, so that what follows happens while its statement is in the server,
    /// and returns its process ID. It fails at once if <paramref name="write"/> ends first.
    /// </summary>
    public async Task<int> WaitForABlockedBackendAsync(Task write, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await OpenOutsideThePoolAsync(cancellationToken);
        await using NpgsqlCommand command = new("SELECT pid FROM pg_stat_activity WHERE application_name = @name AND wait_event_type = 'Lock'", connection);
        command.Parameters.AddWithValue("name", Scope);
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        while (true)
        {
            if (await command.ExecuteScalarAsync(limit.Token) is int pid)
            {
                return pid;
            }

            Assert.IsFalse(write.IsCompleted, "the write ended without waiting for the lock");
            await Task.Delay(10, limit.Token);
        }
    }

    public async Task TerminateBackendAsync(int pid, CancellationToken cancellationToken) =>
        Assert.AreEqual("True", Assert.ContainsSingle(await QueryAsync($"SELECT pg_terminate_backend({pid}, 10000)", cancellationToken)));

    public ValueTask DisposeAsync()
    {
        using NpgsqlConnection connection = new(ConnectionString);
        NpgsqlConnection.ClearPool(connection);
        return ValueTask.CompletedTask;
    }

    private async Task<NpgsqlConnection> OpenOutsideThePoolAsync(CancellationToken cancellationToken)
    {
        NpgsqlConnection connection = new(_server.ConnectionString(_database, b => b.Pooling = false));
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    // Closing the connection rolls the transaction back, which releases the lock.
    private sealed class TableLock(NpgsqlConnection connection) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => connection.DisposeAsync();
    }
}
