using System.Diagnostics;
using System.Security.Cryptography;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Images;
using Npgsql;
using Testcontainers.PostgreSql;

namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>
/// A throwaway PostgreSQL server in a container, for tests and measurements only. <b>The Testcontainers module starts the server with
/// <c>fsync</c>, <c>full_page_writes</c> and <c>synchronous_commit</c> off.</b> The durable form replaces those three arguments; the fast
/// form keeps the module's defaults and must never be used for a figure or to test COMMITTED. Either form reads its settings with
/// <c>SHOW</c> at start and fails when one differs from what it promises. The port is published on the loopback address only, the password is random per run and is never printed, and the
/// resource reaper stays enabled. This file has no test framework dependency, so the benchmark project compiles it too.
/// </summary>
internal sealed class PostgresServer : IAsyncDisposable
{
    /// <summary>The image by tag and digest. Only the major named here is verified.</summary>
    internal const string Image = "postgres:18.7@sha256:5bf055c7e002b432aea71501b03b09c53097f68e4456a87529efb48637fae579";

    /// <summary>
    /// The Testcontainers resource reaper, which removes a run's containers and is given the Docker socket: the version the library
    /// asks for, by digest too.
    /// </summary>
    internal const string ReaperImage = "testcontainers/ryuk:0.14.0@sha256:7c1a8a9a47c780ed0f983770a662f80deb115d95cce3e2daa3d12115b8cd28f0";

    /// <summary>The version the image's tag names, which the server must report.</summary>
    internal const string ServerVersion = "18.7";

    internal const int CpuLimit = 4;
    internal const long MemoryLimitBytes = 4L * 1024 * 1024 * 1024;
    internal const long SharedMemoryBytes = 1L * 1024 * 1024 * 1024;

    private const string UserName = "audit";

    private static readonly string[] RecordedSettings =
    [
        "server_version", "server_encoding", "fsync", "full_page_writes", "synchronous_commit", "synchronous_standby_names",
        "shared_buffers", "max_connections", "max_wal_size", "wal_sync_method", "data_directory",
    ];

    // Every container of the tests and measurements is started here, so this is set before the reaper starts.
    static PostgresServer() => TestcontainersSettings.ResourceReaperImage = new DockerImage(ReaperImage);

    private readonly PostgreSqlContainer _container;
    private readonly string _password;

    private PostgresServer(PostgreSqlContainer container, string password)
    {
        _container = container;
        _password = password;
    }

    /// <summary>The settings read with <c>SHOW</c> at start, and the default database collation.</summary>
    internal Dictionary<string, string> Settings { get; } = new(StringComparer.Ordinal);

    internal string ContainerId => _container.Id;

    /// <param name="durable">Whether the server must report the three durable settings.</param>
    /// <param name="cpuLimit">The container's CPU limit, for a measurement; <see langword="null"/> for none.</param>
    /// <param name="cpuSet">The CPUs the container is pinned to; <see langword="null"/> for any.</param>
    /// <param name="cancellationToken">Ends the start.</param>
    /// <param name="settableByReload">
    /// For a durable server that a test reconfigures: nothing is stated on the command line, which <c>ALTER SYSTEM</c> cannot override,
    /// so the settings are the image's own. They are read and checked like the others.
    /// </param>
    internal static async Task<PostgresServer> StartAsync(bool durable, int? cpuLimit, string? cpuSet, CancellationToken cancellationToken, bool settableByReload = false)
    {
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        PostgreSqlBuilder builder = new PostgreSqlBuilder(Image)
            .WithUsername(UserName)
            .WithPassword(password)
            .WithCreateParameterModifier(parameters =>
            {
                HostConfig host = parameters.HostConfig ??= new HostConfig();

                // The library's port binding publishes on every address. Replace it with one loopback binding and a free port.
                host.PortBindings = new Dictionary<string, IList<PortBinding>>
                {
                    ["5432/tcp"] = [new PortBinding { HostIP = "127.0.0.1", HostPort = string.Empty }],
                };
                host.PublishAllPorts = false;
                // Only a measurement limits CPUs: Docker refuses a limit above the host's count, and a test needs none.
                if (cpuLimit is int cpus)
                {
                    host.NanoCPUs = cpus * 1_000_000_000L;
                }

                host.Memory = MemoryLimitBytes;
                host.ShmSize = SharedMemoryBytes;
                if (cpuSet is not null)
                {
                    host.CpusetCpus = cpuSet;
                }
            });

        if (durable)
        {
            // Drop the module's three non-durable arguments (WithCommand appends otherwise), then state all three.
            builder = builder.WithCommand(new OverwriteEnumerable<string>(Array.Empty<string>()));
            if (!settableByReload)
            {
                builder = builder.WithCommand("-c", "fsync=on", "-c", "full_page_writes=on", "-c", "synchronous_commit=on");
            }
        }

        PostgreSqlContainer container = builder.Build();
        PostgresServer server = new(container, password);
        try
        {
            await container.StartAsync(cancellationToken).ConfigureAwait(false);
            await server.VerifyLoopbackAsync(cancellationToken).ConfigureAwait(false);
            await server.ReadSettingsAsync(cancellationToken).ConfigureAwait(false);
            foreach ((string name, string expected) in ExpectedSettings(durable))
            {
                if (!string.Equals(server.Settings[name], expected, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"The fixture expected {name}='{expected}' and the server reports '{server.Settings[name]}'.");
                }
            }

            if (server.Settings["server_version"].Split(' ')[0] != ServerVersion)
            {
                throw new InvalidOperationException($"The fixture expected PostgreSQL {ServerVersion} and the server reports '{server.Settings["server_version"]}'.");
            }

            return server;
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// The settings a fixture form promises, apart from <c>server_version</c> (compared by its number). <c>datcollate</c> stands for
    /// <c>lc_collate</c>.
    /// </summary>
    internal static (string Name, string Value)[] ExpectedSettings(bool durable)
    {
        string durability = durable ? "on" : "off";
        return
        [
            ("fsync", durability),
            ("full_page_writes", durability),
            ("synchronous_commit", durability),
            ("synchronous_standby_names", string.Empty),
            ("shared_buffers", "128MB"),
            ("server_encoding", "UTF8"),
            ("datcollate", "en_US.utf8"),
        ];
    }

    /// <summary>A connection string for one database. Never write it to output, a log or a file.</summary>
    internal string ConnectionString(string database = "postgres", Action<NpgsqlConnectionStringBuilder>? configure = null)
    {
        NpgsqlConnectionStringBuilder builder = new()
        {
            Host = "127.0.0.1",
            Port = _container.GetMappedPublicPort(5432),
            Username = UserName,
            Password = _password,
            Database = database,
            SslMode = SslMode.Disable,
        };
        configure?.Invoke(builder);
        return builder.ConnectionString;
    }

    internal async Task ExecuteAsync(string database, string sql, CancellationToken cancellationToken, int timeoutSeconds = 600)
    {
        await using NpgsqlConnection connection = new(ConnectionString(database, b => b.Pooling = false));
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new(sql, connection) { CommandTimeout = timeoutSeconds };
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a script with <c>psql</c> inside the container, in one transaction and stopping at the first error, over the local socket
    /// (no password). Returns the exit code.
    /// </summary>
    internal async Task<long> PsqlAsync(string database, string script, CancellationToken cancellationToken)
    {
        string path = "/tmp/script-" + Guid.NewGuid().ToString("N") + ".sql";
        await _container.CopyAsync(System.Text.Encoding.UTF8.GetBytes(script), path, ct: cancellationToken).ConfigureAwait(false);
        ExecResult result = await _container.ExecAsync(
            ["psql", "--username", UserName, "--dbname", database, "--single-transaction", "--set", "ON_ERROR_STOP=1", "--file", path],
            cancellationToken).ConfigureAwait(false);
        return result.ExitCode ?? -1;
    }

    internal async Task<List<string>> QueryAsync(string database, string sql, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = new(ConnectionString(database, b => b.Pooling = false));
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using NpgsqlCommand command = new(sql, connection) { CommandTimeout = 600 };
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        List<string> rows = [];
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string[] values = new string[reader.FieldCount];
            for (int i = 0; i < values.Length; i++)
            {
                values[i] = reader.IsDBNull(i) ? "NULL" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)!;
            }

            rows.Add(string.Join(" | ", values));
        }

        return rows;
    }

    // Proves with the Docker CLI that the published port is bound to the loopback address and nothing else.
    private async Task VerifyLoopbackAsync(CancellationToken cancellationToken)
    {
        ProcessStartInfo start = new("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { "port", _container.Id, "5432/tcp" })
        {
            start.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(start)!;
        string output = await process.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        string[] lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (process.ExitCode != 0 || lines.Length == 0 || !lines.All(l => l.StartsWith("127.0.0.1:", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("The container's port is not bound to the loopback address only.");
        }
    }

    private async Task ReadSettingsAsync(CancellationToken cancellationToken)
    {
        // A bounded retry instead of a fixed sleep: the module's wait strategy has already passed.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                foreach (string name in RecordedSettings)
                {
                    Settings[name] = (await QueryAsync("postgres", "SHOW " + name, cancellationToken).ConfigureAwait(false))[0];
                }

                // lc_collate stopped being a server parameter in PostgreSQL 16: it is a property of each database.
                Settings["datcollate"] = (await QueryAsync("postgres", "SELECT datcollate FROM pg_database WHERE datname = current_database()", cancellationToken).ConfigureAwait(false))[0];
                return;
            }
            catch (NpgsqlException) when (attempt < 30)
            {
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}
