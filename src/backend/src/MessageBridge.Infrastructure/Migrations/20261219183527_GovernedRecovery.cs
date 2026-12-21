using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class GovernedRecovery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Governed",
                table: "whatsapp_dispatch",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "NextEligibleAt",
                table: "whatsapp_dispatch",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Purpose",
                table: "whatsapp_dispatch",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Evidence",
                table: "spending_ledger",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "OriginalEntry",
                table: "spending_ledger",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "NextEligibleAt",
                table: "delivery_view",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "dispatch_identity",
                columns: table => new
                {
                    Scope = table.Column<string>(type: "text", nullable: false),
                    Wrapped = table.Column<byte[]>(type: "bytea", nullable: false),
                    Version = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dispatch_identity", x => x.Scope);
                });

            // The expansion migration retains both old uniqueness constraints. Drain old consumers before this step.
            migrationBuilder.Sql("""
                UPDATE message_processing_history p SET "DispatchScope" = d."Scope"
                FROM whatsapp_dispatch d WHERE p."DispatchScope" IS NULL AND p.id = d."ProcessingId"
                  AND p.message_type = 'SendUtilityCommand' AND p.application_id = d."ApplicationId"
                  AND p.tenant_id = d."TenantId" AND NOT d."Legacy";
                """);
            migrationBuilder.DropIndex("ux_compat_global", "message_processing_history");
            migrationBuilder.DropIndex("ux_compat_product", "message_processing_history");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ux_compat_global",
                table: "message_processing_history",
                columns: new[] { "message_id", "message_type" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_compat_product",
                table: "message_processing_history",
                columns: new[] { "application_id", "tenant_id", "message_type", "message_id" },
                unique: true);

            migrationBuilder.DropTable(
                name: "dispatch_identity");

            migrationBuilder.DropColumn(
                name: "Governed",
                table: "whatsapp_dispatch");

            migrationBuilder.DropColumn(
                name: "NextEligibleAt",
                table: "whatsapp_dispatch");

            migrationBuilder.DropColumn(
                name: "Purpose",
                table: "whatsapp_dispatch");

            migrationBuilder.DropColumn(
                name: "Evidence",
                table: "spending_ledger");

            migrationBuilder.DropColumn(
                name: "OriginalEntry",
                table: "spending_ledger");

            migrationBuilder.DropColumn(
                name: "NextEligibleAt",
                table: "delivery_view");
        }
    }
}
