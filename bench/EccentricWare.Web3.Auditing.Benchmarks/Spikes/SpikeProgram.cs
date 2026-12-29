// Spike entry point (see Harness.cs): `-- spike <name> <output directory>`. PostgreSQL scenarios start a container.
using System.Runtime.InteropServices;
using EccentricWare.Web3.Auditing.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace EccentricWare.Web3.Auditing.Benchmarks.Spikes;

internal static class SpikeProgram
{
    public static async Task<int> RunAsync(string name, string outputDirectory)
    {
        using Output output = new(outputDirectory, name);
        using CancellationTokenSource limit = new(TimeSpan.FromMinutes(60));
        CancellationToken ct = limit.Token;
        using BenchDirectory directory = new("auditing-spike-");
        string? cpuSet = Environment.GetEnvironmentVariable("AUDITING_SPIKE_CPUSET");
        output.Line($"# runtime={RuntimeInformation.FrameworkDescription} os={RuntimeInformation.OSDescription} arch={RuntimeInformation.ProcessArchitecture} cpus={Environment.ProcessorCount} server_gc={System.Runtime.GCSettings.IsServerGC}");

        if (name == "in-process")
        {
            await WriteSpike.InProcessAsync(output);
            return 0;
        }

        bool needsPostgres = name is not ("shapes-sqlite" or "baseline-sqlite" or "plans-sqlite" or "cost-sqlite" or "types-sqlite" or "techniques-sqlite" or "proposed-sqlite" or "row-values");
        PostgresServer? server = null;
        if (needsPostgres)
        {
            server = await PostgresServer.StartAsync(durable: true, PostgresServer.CpuLimit, cpuSet, ct);
            output.Line($"# image={PostgresServer.Image}");
            output.Line($"# container_limits cpus={PostgresServer.CpuLimit} memory_bytes={PostgresServer.MemoryLimitBytes} shm_bytes={PostgresServer.SharedMemoryBytes} cpuset={cpuSet ?? "none"}");
            foreach ((string key, string value) in server.Settings.OrderBy(s => s.Key, StringComparer.Ordinal))
            {
                output.Line($"# show {key}={value}");
            }

            output.Line("# data_volume=anonymous Docker volume under the Docker root on an ext4 volume (not tmpfs)");
        }

        try
        {
            switch (name)
            {
                case "env":
                    await RoundTripAsync(output, server!, ct);
                    break;
                case "shapes-postgres":
                {
                    await server!.ExecuteAsync("postgres", "CREATE DATABASE shapes", ct);
                    string connection = server.ConnectionString("shapes");
                    DbContextOptions<SpikeContext> options = SpikeData.Postgres(connection);
                    SpikeFactory fresh = new(options);
                    await using (SpikeContext db = fresh.CreateDbContext())
                    {
                        await db.Database.EnsureCreatedAsync(ct);
                        await SpikeData.RestoreSpikeIndexesAsync(db, ct);
                        await db.Database.ExecuteSqlRawAsync("CREATE INDEX ix_time ON web3_audit_events (scope, observed_at_ms, event_id)", ct);
                    }

                    await SpikeData.SeedAsync(fresh, 5000);
                    await server.ExecuteAsync("shapes", "VACUUM ANALYZE web3_audit_events", ct);
                    await RoundTripAsync(output, server, ct);
                    await Shapes.RunAsync(output, "postgres", fresh, new PooledDbContextFactory<SpikeContext>(options));
                    break;
                }

                case "shapes-sqlite":
                {
                    DbContextOptions<SpikeContext> options = SpikeData.Sqlite(directory.Combine("shapes.db"));
                    SpikeFactory fresh = new(options);
                    await CreateSqliteAsync(fresh);
                    await SpikeData.SeedAsync(fresh, 5000);
                    await Shapes.RunAsync(output, "sqlite", fresh, new PooledDbContextFactory<SpikeContext>(options));
                    break;
                }

                case "baseline-sqlite":
                    foreach (string mode in new[] { "wal", "delete" })
                    {
                        DbContextOptions<SpikeContext> options = SpikeData.Sqlite(directory.Combine($"baseline-{mode}.db"));
                        SpikeFactory fresh = new(options);
                        await CreateSqliteAsync(fresh);
                        await using (SpikeContext db = fresh.CreateDbContext())
                        {
                            await db.Database.ExecuteSqlRawAsync(mode == "wal" ? "PRAGMA journal_mode=wal" : "PRAGMA journal_mode=delete", ct);
                        }

                        // synchronous stays at the default, FULL, in both passes, and FULL is not COMMITTED on a delete journal.
                        await WriteSpike.BaselineAsync(output, "sqlite-" + mode, fresh, mode == "wal" ? AuditReceiptStatus.Committed : AuditReceiptStatus.Accepted);
                    }

                    break;
                case "baseline-postgres":
                {
                    await server!.ExecuteAsync("postgres", "CREATE DATABASE baseline", ct);
                    SpikeFactory fresh = new(SpikeData.Postgres(server.ConnectionString("baseline")));
                    await using (SpikeContext db = fresh.CreateDbContext())
                    {
                        await db.Database.EnsureCreatedAsync(ct);
                        await SpikeData.RestoreSpikeIndexesAsync(db, ct);
                    }

                    await RoundTripAsync(output, server, ct);
                    await WriteSpike.BaselineAsync(output, "postgres", fresh, AuditReceiptStatus.Accepted);
                    break;
                }

                case "durability":
                {
                    await server!.ExecuteAsync("postgres", "CREATE DATABASE dur", ct);
                    SpikeFactory fresh = new(SpikeData.Postgres(server.ConnectionString("dur")));
                    await using (SpikeContext db = fresh.CreateDbContext())
                    {
                        await db.Database.EnsureCreatedAsync(ct);
                        await SpikeData.RestoreSpikeIndexesAsync(db, ct);
                    }

                    await RoundTripAsync(output, server, ct);
                    await WriteSpike.DurabilityShapesAsync(output, fresh);
                    break;
                }

                case "types-postgres":
                    await server!.ExecuteAsync("postgres", "CREATE DATABASE types", ct);
                    await WriteSpike.RecordTypeAsync(output, "postgres", new DbContextOptionsBuilder<RecordTypeContext>().UseNpgsql(server.ConnectionString("types")).Options);
                    break;
                case "types-sqlite":
                {
                    string path = directory.Combine("types.db");
                    DbContextOptions<RecordTypeContext> options = new DbContextOptionsBuilder<RecordTypeContext>().UseSqlite("Data Source=" + path).Options;
                    await using (RecordTypeContext db = new(options))
                    {
                        await db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().CreateAsync(ct);
                        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=wal", ct);
                    }

                    await WriteSpike.RecordTypeAsync(output, "sqlite", options);
                    break;
                }

                case "techniques":
                {
                    await server!.ExecuteAsync("postgres", "CREATE DATABASE tech", ct);
                    DbContextOptions<SpikeContext> options = SpikeData.Postgres(server.ConnectionString("tech"));
                    SpikeFactory fresh = new(options);
                    await using (SpikeContext db = fresh.CreateDbContext())
                    {
                        await db.Database.EnsureCreatedAsync(ct);
                        await SpikeData.RestoreSpikeIndexesAsync(db, ct);
                        await db.Database.ExecuteSqlRawAsync("CREATE INDEX ix_time ON web3_audit_events (scope, observed_at_ms, event_id)", ct);
                    }

                    await SpikeData.SeedAsync(fresh, 2000);
                    await server.ExecuteAsync("tech", "VACUUM ANALYZE web3_audit_events", ct);
                    await RoundTripAsync(output, server, ct);
                    SpikeFactory prepared = new(SpikeData.Postgres(server.ConnectionString("tech", b => { b.MaxAutoPrepare = 20; b.AutoPrepareMinUsages = 2; b.ApplicationName = "prepared"; })));
                    await WriteSpike.TechniquesAsync(output, "postgres", fresh, new PooledDbContextFactory<SpikeContext>(options), prepared);
                    break;
                }

                // Its own process: a static compiled query is bound to the first model it meets.
                case "techniques-sqlite":
                {
                    DbContextOptions<SpikeContext> lite = SpikeData.Sqlite(directory.Combine("tech.db"));
                    SpikeFactory liteFresh = new(lite);
                    await CreateSqliteAsync(liteFresh);
                    await SpikeData.SeedAsync(liteFresh, 2000);
                    await WriteSpike.TechniquesAsync(output, "sqlite", liteFresh, new PooledDbContextFactory<SpikeContext>(lite), null);
                    break;
                }

                case "plans-postgres":
                    await PlanSpike.PostgresAsync(output, server!, ct);
                    break;
                case "cost-postgres":
                    await PlanSpike.PostgresWriteCostAsync(output, server!, ct);
                    break;
                case "plans-sqlite":
                    await PlanSpike.SqliteAsync(output, directory.FullPath);
                    break;
                case "cost-sqlite":
                    await PlanSpike.SqliteWriteCostAsync(output, directory.FullPath);
                    break;
                case "accessors":
                    await AccessorSpike.RunAsync(output, server!.ConnectionString(), ct);
                    break;
                case "concurrency":
                {
                    await server!.ExecuteAsync("postgres", "CREATE DATABASE load", ct);
                    DbContextOptions<SpikeContext> options = SpikeData.Postgres(server.ConnectionString("load", b => b.MaxPoolSize = 50));
                    SpikeFactory fresh = new(options);
                    await using (SpikeContext db = fresh.CreateDbContext())
                    {
                        await db.Database.EnsureCreatedAsync(ct);
                        await SpikeData.RestoreSpikeIndexesAsync(db, ct);
                        await db.Database.ExecuteSqlRawAsync("CREATE INDEX ix_time ON web3_audit_events (scope, observed_at_ms, event_id)", ct);
                    }

                    await SpikeData.SeedAsync(fresh, 5000);
                    await server.ExecuteAsync("load", "VACUUM ANALYZE web3_audit_events", ct);
                    await RoundTripAsync(output, server, ct);
                    await ConcurrencySpike.RunAsync(output, fresh, new PooledDbContextFactory<SpikeContext>(options));
                    break;
                }

                case "collation-read":
                    await ConcurrencySpike.CollationReadAsync(output, server!, ct);
                    break;
                case "proposed-postgres":
                {
                    await server!.ExecuteAsync("postgres", "CREATE DATABASE proposed", ct);
                    DbContextOptions<SpikeContext> options = SpikeData.Postgres(server.ConnectionString("proposed"));
                    SpikeFactory fresh = new(options);
                    PooledDbContextFactory<SpikeContext> pooled = new(options);
                    await using (await ProposedShape.PrepareAsync(fresh))
                    {
                    }

                    await server.ExecuteAsync("proposed", "VACUUM ANALYZE web3_audit_events", ct);
                    await RoundTripAsync(output, server, ct);
                    await ProposedShape.RunAsync(output, "postgres", fresh, pooled, rounds: 3, concurrent: true);
                    await ProposedShape.WriterAsync(output, "postgres", fresh, pooled);
                    break;
                }

                case "proposed-sqlite":
                {
                    DbContextOptions<SpikeContext> options = SpikeData.Sqlite(directory.Combine("proposed.db"));
                    SpikeFactory fresh = new(options);
                    PooledDbContextFactory<SpikeContext> pooled = new(options);
                    await using (await ProposedShape.PrepareAsync(fresh))
                    {
                    }

                    await ProposedShape.SqliteAccessorsAsync(output);
                    await ProposedShape.RunAsync(output, "sqlite", fresh, pooled, rounds: 2, concurrent: false);
                    await ProposedShape.WriterAsync(output, "sqlite", fresh, pooled);
                    break;
                }

                case "row-values":
                    EvidenceSpike.RowValues(output);
                    break;
                case "returning-triggers":
                    await EvidenceSpike.TriggersAsync(output, server!, ct);
                    break;
                case "collation":
                    await WriteSpike.CollationAsync(output, server!, ct);
                    break;
                default:
                    Console.Error.WriteLine("unknown spike " + name);
                    return 1;
            }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (server is not null)
            {
                await server.DisposeAsync();
            }
        }

        return 0;
    }

    private static async Task CreateSqliteAsync(SpikeFactory factory)
    {
        await using SpikeContext db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        await SpikeData.RestoreSpikeIndexesAsync(db);
        await db.Database.ExecuteSqlRawAsync("CREATE INDEX ix_time ON web3_audit_events (scope, observed_at_ms, event_id)");
    }

    // The median round trip of SELECT 1 through the same path as the measurements (a pooled connection on the loopback port).
    private static async Task RoundTripAsync(Output output, PostgresServer server, CancellationToken ct)
    {
        await using NpgsqlDataSource source = NpgsqlDataSource.Create(server.ConnectionString());
        Sample sample = await Harness.MeasureAsync(async _ =>
        {
            await using NpgsqlCommand command = source.CreateCommand("SELECT 1");
            await command.ExecuteScalarAsync(ct);
        }, 100, 3, 200);
        output.Line($"round_trip select_1 {sample}");
    }
}
