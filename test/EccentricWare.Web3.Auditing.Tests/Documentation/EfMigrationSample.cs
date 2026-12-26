using EccentricWare.Web3.Auditing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using HostDbContext = EccentricWare.Web3.Auditing.Tests.Documentation.DocSamples.HostDbContext;

namespace EccentricWare.Web3.Auditing.Tests.Documentation;

/// <summary>
/// The migrations shown in docs/migrations.md. DocSamples.cs holds the other samples; these are kept here because tests also apply
/// them to real databases (EfMigrationSampleTests and EfMigrationPostgresTests), with the model snapshots under Ef/Snapshots.
/// Edit the sample here first, then copy it.
/// </summary>
internal static class EfMigrationSample
{
    #region sample:ef-migration
    // `dotnet ef migrations add` writes the migration (its attributes in a .Designer.cs file) and the model snapshot.
    // Only the two method bodies are replaced.
    [DbContext(typeof(HostDbContext))]
    [Migration("20260101000000_AddWeb3AuditEvents")]
    public sealed class AddWeb3AuditEvents : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.CreateWeb3AuditTable();

        // Dropping the table destroys the audit evidence in it.
        protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropWeb3AuditTable();
    }
    #endregion

    #region sample:ef-migration-schema
    // A PostgreSQL host that keeps the audit table in the schema "audit_log". The model and the migration must name the same schema.
    public sealed class AuditSchemaDbContext(DbContextOptions<AuditSchemaDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.AddWeb3Auditing();
            modelBuilder.Entity<Web3AuditRecord>().ToTable("web3_audit_events", "audit_log"); // the audit table only
        }
    }

    [DbContext(typeof(AuditSchemaDbContext))]
    [Migration("20260101000000_AddWeb3AuditEvents")]
    public sealed class AddWeb3AuditEventsInItsSchema : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.CreateWeb3AuditTable(schema: "audit_log");

        protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropWeb3AuditTable(schema: "audit_log");
    }
    #endregion
}

/// <summary>The migration of the PostgreSQL test host: the same two calls, for its own context.</summary>
[DbContext(typeof(PostgresMigrationContext))]
[Migration("20260101000000_AddWeb3AuditEvents")]
internal sealed class AddWeb3AuditEventsOnPostgres : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.CreateWeb3AuditTable();

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropWeb3AuditTable();
}

/// <summary>
/// A migration that puts the table in a schema named after the test server's role, to show what PostgreSQL's search_path then does to
/// EF Core's unqualified history table. A host must not do this.
/// </summary>
[DbContext(typeof(SchemaContext))]
[Migration("20260101000000_AddWeb3AuditEvents")]
internal sealed class AddWeb3AuditEventsInTheRolesSchema : Migration
{
    internal const string Schema = "audit";

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.CreateWeb3AuditTable(Schema);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropWeb3AuditTable(Schema);
}
