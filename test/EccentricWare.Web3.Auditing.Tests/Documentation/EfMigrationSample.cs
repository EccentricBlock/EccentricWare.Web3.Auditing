using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using HostDbContext = EccentricWare.Web3.Auditing.Tests.Documentation.DocSamples.HostDbContext;

namespace EccentricWare.Web3.Auditing.Tests.Documentation;

/// <summary>
/// The migration shown in docs/ef-writer.md. DocSamples.cs holds the other samples; this one is kept here so the page can show a
/// migration that compiles. EfDocumentationTests compares the page's block with the region below, and EfMigrationSampleTests applies
/// its SQL to SQLite and compares the schema with the one EF Core creates from the model. Edit the sample here first, then copy it.
/// </summary>
internal static class EfMigrationSample
{
    #region sample:ef-migration
    [DbContext(typeof(HostDbContext))]
    [Migration("20260101000000_AddWeb3AuditEvents")]
    public sealed class AddWeb3AuditEvents : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "web3_audit_events",
                columns: table => new
                {
                    scope = table.Column<string>(maxLength: 64, nullable: false),
                    event_id = table.Column<string>(maxLength: 64, nullable: false),
                    producer = table.Column<string>(maxLength: 64, nullable: false),
                    operation_id = table.Column<string>(maxLength: 64, nullable: false),
                    item_ordinal = table.Column<int>(nullable: false),
                    attempt_id = table.Column<string>(maxLength: 64, nullable: false),
                    kind = table.Column<string>(maxLength: 16, nullable: false),
                    observed_at_ms = table.Column<long>(nullable: false),
                    parent_event_id = table.Column<string>(maxLength: 64, nullable: true),
                    disposition = table.Column<string>(maxLength: 16, nullable: true),
                    outcome = table.Column<string>(maxLength: 16, nullable: true),
                    action_withheld = table.Column<bool>(nullable: false),
                    content_fingerprint = table.Column<string>(maxLength: 16, fixedLength: true, nullable: false),
                    schema_version = table.Column<int>(nullable: false),
                    record = table.Column<string>(nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_web3_audit_events", x => new { x.scope, x.event_id });
                });

            migrationBuilder.CreateIndex(
                name: "ix_web3_audit_events_scope_operation_item",
                table: "web3_audit_events",
                columns: new[] { "scope", "operation_id", "item_ordinal" });
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "web3_audit_events");
        }
    }
    #endregion
}
