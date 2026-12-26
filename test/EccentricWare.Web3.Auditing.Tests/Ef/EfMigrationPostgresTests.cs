using System.Text;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using AddWeb3AuditEventsInTheRolesSchema = EccentricWare.Web3.Auditing.Tests.Documentation.AddWeb3AuditEventsInTheRolesSchema;
using AuditSchemaDbContext = EccentricWare.Web3.Auditing.Tests.Documentation.EfMigrationSample.AuditSchemaDbContext;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>
/// The migration helper and the PostgreSQL script on real databases: the catalogue of each against the expected table, a host's
/// <c>Migrate</c> (test code: the package never calls it), a schema other than the default, what a model and a migration that disagree
/// about the schema do, and what the helper's collation <c>C</c> changes. Each test uses databases of its own that start empty.
/// </summary>
[TestClass]
[TestCategory(PostgresFixture.Category)]
public sealed class EfMigrationPostgresTests
{
    public TestContext? TestContext { get; set; }

    private CancellationToken Token => TestContext!.CancellationToken;

    private Task<PostgresScope> EmptyAsync() => PostgresFixture.Durable.EmptyScopeAsync(Token);

    private static DbContextOptions<TContext> Options<TContext>(PostgresScope pg, Action<DbContextOptionsBuilder<TContext>>? configure = null)
        where TContext : DbContext
    {
        DbContextOptionsBuilder<TContext> builder = new DbContextOptionsBuilder<TContext>().UseNpgsql(pg.ConnectionString);
        configure?.Invoke(builder);
        return builder.Options;
    }

    // What a host without a history table would run: the helper's operations through its own context's SQL generator.
    private async Task CreateWithTheHelperAsync(PostgresScope pg, string? schema)
    {
        await using PostgresMigrationContext context = new(Options<PostgresMigrationContext>(pg));
        MigrationBuilder builder = new(context.Database.ProviderName);
        builder.CreateWeb3AuditTable(schema);
        await AuditSqlScripts.ApplyToPostgresAsync(pg.ConnectionString, AuditSqlScripts.Sql(context, builder.Operations), Token);
    }

    private sealed class Factory<TContext>(Func<TContext> create) : IDbContextFactory<TContext>
        where TContext : DbContext
    {
        public TContext CreateDbContext() => create();
    }

    private static EfAuditWriter<TContext> Writer<TContext>(Func<TContext> create)
        where TContext : DbContext => new(new Factory<TContext>(create), new EfAuditWriterOptions());

    private async Task<int> RowsAsync(PostgresScope pg, string table) =>
        int.Parse((await pg.QueryAsync("SELECT count(*) FROM " + table, Token))[0], System.Globalization.CultureInfo.InvariantCulture);

    // ---- the catalogue ----

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task Migrate_TheHelpersMigration_TheScript_AndTheModel_GiveTheExpectedTable()
    {
        await using PostgresScope migrated = await EmptyAsync();
        await using PostgresScope scripted = await EmptyAsync();
        await using PostgresScope created = await EmptyAsync();

        await using (PostgresMigrationContext context = new(Options<PostgresMigrationContext>(migrated)))
        {
            await context.Database.MigrateAsync(Token);
        }

        await AuditSqlScripts.ApplyToPostgresAsync(scripted.ConnectionString, AuditSqlScripts.Read(AuditSqlScripts.PostgresPath), Token);
        await using (PostgresMigrationContext context = new(Options<PostgresMigrationContext>(created)))
        {
            await context.Database.EnsureCreatedAsync(Token);
        }

        CollectionAssert.AreEqual(AuditCatalogue.ExpectedPostgres(), await AuditCatalogue.PostgresAsync(migrated, Token), "the migration");
        CollectionAssert.AreEqual(AuditCatalogue.ExpectedPostgres(), await AuditCatalogue.PostgresAsync(scripted, Token), "the script");

        // The model carries no provider annotation, so the table made from it alone differs by the collation and nothing else.
        CollectionAssert.AreEqual(AuditCatalogue.ExpectedPostgres(keyCollation: null), await AuditCatalogue.PostgresAsync(created, Token), "the model");

        // The database's own collation is not C, so the C above is the script's and the migration's, not an inherited default.
        CollectionAssert.AreEqual(new[] { "en_US.utf8 | UTF8" }, await scripted.QueryAsync("SELECT datcollate, pg_encoding_to_char(encoding) FROM pg_database WHERE datname = current_database()", Token));
    }

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task TheScript_RunAsTheDocumentationSays_WithPsqlInOneTransaction_CreatesTheTable_AndFailsAsAWholeTheSecondTime()
    {
        await using PostgresScope pg = await EmptyAsync();
        await using PostgresScope half = await EmptyAsync();
        string script = AuditSqlScripts.Read(AuditSqlScripts.PostgresPath);

        Assert.AreEqual(0, await pg.PsqlAsync(script, Token));
        CollectionAssert.AreEqual(AuditCatalogue.ExpectedPostgres(), await AuditCatalogue.PostgresAsync(pg, Token));
        Assert.AreNotEqual(0, await pg.PsqlAsync(script, Token), "nothing is created conditionally");

        // The last statement fails on an index name that is taken; the one transaction leaves no table behind.
        await AuditSqlScripts.ApplyToPostgresAsync(half.ConnectionString, "CREATE TABLE other (x int); CREATE INDEX ix_web3_audit_events_scope_observed_event ON other (x)", Token);
        Assert.AreNotEqual(0, await half.PsqlAsync(script, Token));
        CollectionAssert.AreEqual(Array.Empty<string>(), await AuditCatalogue.PostgresAsync(half, Token));
    }

    // ---- a host's migrations ----

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task AfterMigrate_TheModelHasNoPendingChanges_AModelOnlyChangeIsOne_AndDownDropsTheTable()
    {
        await using PostgresScope pg = await EmptyAsync();
        await using PostgresMigrationContext context = new(Options<PostgresMigrationContext>(pg));

        await context.Database.MigrateAsync(Token);
        await context.Database.MigrateAsync(Token);

        Assert.IsFalse(context.Database.HasPendingModelChanges());
        CollectionAssert.AreEqual(new[] { "20260101000000_AddWeb3AuditEvents" }, (await context.Database.GetAppliedMigrationsAsync(Token)).ToArray());
        await using (PostgresMigrationContext changed = new(Options<PostgresMigrationContext>(pg, b => b.ReplaceService<IModelCustomizer, ExtraIndexCustomizer>())))
        {
            Assert.IsTrue(changed.Database.HasPendingModelChanges(), "an index added to the model is a pending change");
        }

        await context.GetService<IMigrator>().MigrateAsync(Migration.InitialDatabase, Token);

        CollectionAssert.AreEqual(Array.Empty<string>(), await AuditCatalogue.PostgresAsync(pg, Token));
    }

    // The documentation asks for a writer role that may only insert and read. The table is created by another role.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task AWriterRoleWithInsertAndSelectOnly_StoresRetriesAndConflicts()
    {
        await using PostgresScope pg = await EmptyAsync();
        await CreateWithTheHelperAsync(pg, schema: null);
        string role = "writer_" + Guid.NewGuid().ToString("N")[..16];
        string password = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
        await pg.QueryAsync($"CREATE ROLE {role} LOGIN PASSWORD '{password}'; GRANT INSERT, SELECT ON web3_audit_events TO {role}", Token);
        string asWriter = new NpgsqlConnectionStringBuilder(pg.ConnectionString) { Username = role, Password = password }.ConnectionString;
        EfAuditWriter<SchemaContext> writer = Writer(() => SchemaContext.Create(asWriter, schema: null));

        await AssertStoredRetriedAndConflictedAsync(writer, pg.Scope);

        await using NpgsqlConnection connection = new(asWriter);
        await connection.OpenAsync(Token);
        foreach (string statement in new[] { "UPDATE web3_audit_events SET record = record", "DELETE FROM web3_audit_events", "TRUNCATE web3_audit_events" })
        {
            await using NpgsqlCommand command = new(statement, connection);
            PostgresException refused = await Assert.ThrowsExactlyAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Token));
            Assert.AreEqual(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState, statement);
        }

        await connection.CloseAsync();
        NpgsqlConnection.ClearPool(connection);
    }

    // ---- a schema other than the default ----

    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task TheSchemaSample_Migrates_AndTheWriterAndItsResolutionReadUseThatSchema_NotATableOfTheSameNameInTheDefault()
    {
        await using PostgresScope pg = await EmptyAsync();
        await AuditSqlScripts.ApplyToPostgresAsync(pg.ConnectionString, AuditSqlScripts.Read(AuditSqlScripts.PostgresPath), Token);
        await using (AuditSchemaDbContext context = new(Options<AuditSchemaDbContext>(pg)))
        {
            await context.Database.MigrateAsync(Token);
            Assert.IsFalse(context.Database.HasPendingModelChanges());
        }

        CollectionAssert.AreEqual(
            AuditCatalogue.ExpectedPostgres("audit_log").Concat(AuditCatalogue.ExpectedPostgres()).Order(StringComparer.Ordinal).ToArray(),
            (await AuditCatalogue.PostgresAsync(pg, Token)).Order(StringComparer.Ordinal).ToArray());
        CommandScript commands = new();
        EfAuditWriter<AuditSchemaDbContext> writer = Writer(() => new AuditSchemaDbContext(Options<AuditSchemaDbContext>(pg, b => b.AddInterceptors(commands))));

        await AssertStoredRetriedAndConflictedAsync(writer, pg.Scope);

        Assert.AreEqual((3, 2), (commands.Inserts, commands.Selects), "the retry and the conflict were each resolved by one read");
        Assert.Contains("audit_log.web3_audit_events", commands.SelectText!);
        Assert.AreEqual((1, 0), (await RowsAsync(pg, "audit_log.web3_audit_events"), await RowsAsync(pg, "public.web3_audit_events")));

        await using (AuditSchemaDbContext context = new(Options<AuditSchemaDbContext>(pg)))
        {
            await context.GetService<IMigrator>().MigrateAsync(Migration.InitialDatabase, Token);
        }

        CollectionAssert.AreEqual(AuditCatalogue.ExpectedPostgres(), await AuditCatalogue.PostgresAsync(pg, Token), "Down drops the table of its schema only");
    }

    // HasDefaultSchema moves every table of the host's model, and a reserved word and the longest accepted name need EF Core's quoting.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow(DefaultSchemaCustomizer.Schema)]
    [DataRow("order")]
    [DataRow("_abcdefghijklmnopqrstuvwxyz_0123456789_abcdefghijklmnopqrstuvwx")]
    public async Task AHostWithADefaultSchema_AndTheHelperGivenIt_WritesRetriesAndConflictsThere(string schema)
    {
        Assert.IsTrue(schema.Length is <= 12 or 63, "the long row is the longest accepted name");
        await using PostgresScope pg = await EmptyAsync();
        await CreateWithTheHelperAsync(pg, schema);

        CollectionAssert.AreEqual(AuditCatalogue.ExpectedPostgres(schema), await AuditCatalogue.PostgresAsync(pg, Token), "the name is neither cut nor folded");
        EfAuditWriter<SchemaContext> writer = Writer(() => SchemaContext.Create(pg.ConnectionString, schema));

        await AssertStoredRetriedAndConflictedAsync(writer, pg.Scope);

        Assert.AreEqual(1, await RowsAsync(pg, $"\"{schema}\".web3_audit_events"));
    }

    private async Task AssertStoredRetriedAndConflictedAsync<TContext>(EfAuditWriter<TContext> writer, string scope)
        where TContext : DbContext
    {
        Web3AuditEvent entry = TestEvents.Decision("evt-1", scope);
        Web3AuditEvent other = (EventSpec.Decision() with { Scope = scope, EventId = "evt-1", FindingCodes = ["X"] }).Build();

        AuditReceipt first = await writer.WriteAsync(entry, Token);
        AuditReceipt retry = await writer.WriteAsync(entry, Token);
        AuditReceipt conflict = await writer.WriteAsync(other, Token);

        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.Retained), (first.Status, first.Reason));
        Assert.AreEqual((AuditReceiptStatus.Accepted, AuditReceiptReason.DuplicateRetry), (retry.Status, retry.Reason));
        Assert.AreEqual((AuditReceiptStatus.Failed, AuditReceiptReason.Conflict), (conflict.Status, conflict.Reason));
    }

    // Neither EF Core nor the writer compares the model's schema with the table's. The documentation says what follows.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    [DataRow("tenant_audit", null)]
    [DataRow(null, "tenant_audit")]
    public async Task AModelAndAMigrationThatDisagreeAboutTheSchema_MakeEveryWriteUnknown_AndStoreNothing(string? helperSchema, string? modelSchema)
    {
        await using PostgresScope pg = await EmptyAsync();
        await CreateWithTheHelperAsync(pg, helperSchema);
        EfAuditWriter<SchemaContext> writer = Writer(() => SchemaContext.Create(pg.ConnectionString, modelSchema));
        Web3AuditEvent entry = TestEvents.Decision("evt-1", pg.Scope);

        AuditReceipt first = await writer.WriteAsync(entry, Token);
        AuditReceipt retry = await writer.WriteAsync(entry, Token);

        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), (first.Status, first.Reason));
        Assert.AreEqual((AuditReceiptStatus.Unknown, AuditReceiptReason.None), (retry.Status, retry.Reason));
        Assert.AreEqual(0, await RowsAsync(pg, helperSchema is null ? "public.web3_audit_events" : helperSchema + ".web3_audit_events"));
    }

    // PostgreSQL's default search_path starts with the schema named after the connecting role. A schema of that name therefore
    // captures a table that no schema qualifies, which the documentation warns about.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task ASchemaNamedAfterTheConnectingRole_IsWhereAModelWithNoSchemaWrites()
    {
        await using PostgresScope pg = await EmptyAsync();
        string role = Assert.ContainsSingle(await pg.QueryAsync("SELECT current_user", Token));
        await CreateWithTheHelperAsync(pg, schema: null);
        await CreateWithTheHelperAsync(pg, role);
        EfAuditWriter<SchemaContext> writer = Writer(() => SchemaContext.Create(pg.ConnectionString, schema: null));

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Decision("evt-1", pg.Scope), Token);

        Assert.AreEqual(AuditReceiptReason.Retained, receipt.Reason);
        Assert.AreEqual((1, 0), (await RowsAsync(pg, role + ".web3_audit_events"), await RowsAsync(pg, "public.web3_audit_events")));
    }

    // The same search_path rule reaches EF Core's history table: it is made in public before the schema exists and looked for in the
    // schema afterwards, so the second run does not see that the first one applied the migration.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task ASchemaNamedAfterTheMigratingRole_BreaksTheHistory_SoASecondMigrateFails()
    {
        await using PostgresScope pg = await EmptyAsync();
        CollectionAssert.AreEqual(new[] { AddWeb3AuditEventsInTheRolesSchema.Schema }, await pg.QueryAsync("SELECT current_user", Token));
        await using SchemaContext context = SchemaContext.Create(pg.ConnectionString, AddWeb3AuditEventsInTheRolesSchema.Schema);
        await context.Database.MigrateAsync(Token);

        PostgresException error = await Assert.ThrowsExactlyAsync<PostgresException>(() => context.Database.MigrateAsync(Token));

        Assert.AreEqual(PostgresErrorCodes.DuplicateTable, error.SqlState);
    }

    // ---- collation ----

    // "C" orders by the bytes of the UTF-8 text, whatever the database's locale: not as .NET's ordinal comparison orders
    // supplementary-plane letters, and not as en_US.utf8 orders upper and lower case.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task OnTheHelpersTable_EventIdsOrderByTheirBytes_AndSupplementaryPlaneIdentifiersRoundTrip()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        await using PostgresScope pg = await EmptyAsync();
        await using PostgresScope model = await EmptyAsync();
        await CreateWithTheHelperAsync(pg, schema: null);
        await using (PostgresMigrationContext context = new(Options<PostgresMigrationContext>(model)))
        {
            await context.Database.EnsureCreatedAsync(Token);
        }

        // Upper case, lower case, a letter in U+E000 to U+FFFF (fullwidth a) and a supplementary-plane letter (U+20000).
        string[] ids = ["a1", "B1", "\uff41", "\ud840\udc00", "x_", "10", "9"];
        string[] byBytes = [.. ids.OrderBy(Encoding.UTF8.GetBytes, Comparer<byte[]>.Create((x, y) => x.AsSpan().SequenceCompareTo(y)))];
        CollectionAssert.AreNotEqual(ids.Order(StringComparer.Ordinal).ToArray(), byBytes, "the sample must tell the two orders apart");

        foreach (PostgresScope database in new[] { pg, model })
        {
            EfAuditWriter<PostgresMigrationContext> writer = Writer(() => new PostgresMigrationContext(Options<PostgresMigrationContext>(database)));
            foreach (string id in ids)
            {
                Web3AuditEvent entry = TestEvents.Decision(id, database.Scope);
                Assert.AreEqual(AuditReceiptReason.Retained, (await writer.WriteAsync(entry, Token)).Reason);
                Assert.AreEqual(AuditReceiptReason.DuplicateRetry, (await writer.WriteAsync(entry, Token)).Reason);
            }
        }

        CollectionAssert.AreEqual(byBytes, await pg.QueryAsync("SELECT event_id FROM web3_audit_events ORDER BY event_id", Token), "the helper's table");
        CollectionAssert.AreNotEqual(byBytes, await model.QueryAsync("SELECT event_id FROM web3_audit_events ORDER BY event_id", Token), "without the helper the locale orders them");
    }

    // The limit the documentation states: the model does not carry the collation, so an alteration that does not state it loses it.
    [TestMethod]
    [Timeout(PostgresFixture.TestTimeout)]
    public async Task AlteringACollatedColumnWithoutStatingTheCollation_ResetsIt()
    {
        await using PostgresScope pg = await EmptyAsync();
        await CreateWithTheHelperAsync(pg, schema: null);
        await using PostgresMigrationContext context = new(Options<PostgresMigrationContext>(pg));
        MigrationBuilder builder = new(context.Database.ProviderName);
        builder.AlterColumn<string>(name: "event_id", table: "web3_audit_events", maxLength: 128, nullable: false, oldClrType: typeof(string), oldMaxLength: 64, oldNullable: false);

        await AuditSqlScripts.ApplyToPostgresAsync(pg.ConnectionString, AuditSqlScripts.Sql(context, builder.Operations), Token);

        CollectionAssert.AreEqual(
            new[] { "NULL" },
            await pg.QueryAsync("SELECT collation_name FROM information_schema.columns WHERE table_name = 'web3_audit_events' AND column_name = 'event_id'", Token));
    }
}
