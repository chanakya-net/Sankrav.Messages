using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class DispatchGovernance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameIndex(name: "IX_message_processing_history_message_id_message_type",
                newName: "ux_compat_global", table: "message_processing_history");

            migrationBuilder.RenameIndex(name: "ux_processing_scope",
                newName: "ux_compat_product", table: "message_processing_history");

            migrationBuilder.AddColumn<string>(
                name: "DispatchScope",
                table: "message_processing_history",
                type: "text",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE message_processing_history p SET "DispatchScope" = d."Scope"
                FROM whatsapp_dispatch d WHERE d."ProcessingId" = p.id AND p.message_type = 'SendUtilityCommand'
                  AND p.application_id = d."ApplicationId" AND p.tenant_id = d."TenantId" AND NOT d."Legacy";
                """);

            migrationBuilder.AddColumn<bool>(
                name: "Billable",
                table: "delivery_inbox",
                type: "boolean",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "contact_fact",
                columns: table => new
                {
                    Scope = table.Column<string>(type: "text", nullable: false),
                    Event = table.Column<string>(type: "text", nullable: false),
                    Fingerprint = table.Column<string>(type: "text", nullable: false),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    Recipient = table.Column<string>(type: "text", nullable: false),
                    App = table.Column<string>(type: "text", nullable: false),
                    Tenant = table.Column<string>(type: "text", nullable: false),
                    Purpose = table.Column<string>(type: "text", nullable: false),
                    Reference = table.Column<string>(type: "text", nullable: false),
                    Notice = table.Column<string>(type: "text", nullable: false),
                    Source = table.Column<string>(type: "text", nullable: false),
                    Effective = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Recorded = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Renewal = table.Column<string>(type: "text", nullable: true),
                    Late = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_contact_fact", x => new { x.Scope, x.Event });
                });

            migrationBuilder.CreateTable(
                name: "dispatch_permit",
                columns: table => new
                {
                    Scope = table.Column<string>(type: "text", nullable: false),
                    Bucket = table.Column<string>(type: "text", nullable: false),
                    Window = table.Column<long>(type: "bigint", nullable: false),
                    Count = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dispatch_permit", x => new { x.Scope, x.Bucket });
                });

            migrationBuilder.CreateTable(
                name: "dispatch_ready",
                columns: table => new
                {
                    DispatchId = table.Column<Guid>(type: "uuid", nullable: false),
                    Scope = table.Column<string>(type: "text", nullable: false),
                    App = table.Column<string>(type: "text", nullable: false),
                    Merchant = table.Column<string>(type: "text", nullable: false),
                    Due = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Envelope = table.Column<byte[]>(type: "bytea", nullable: false),
                    KeyVersion = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dispatch_ready", x => x.DispatchId);
                    table.ForeignKey(
                        name: "FK_dispatch_ready_whatsapp_dispatch_DispatchId",
                        column: x => x.DispatchId,
                        principalTable: "whatsapp_dispatch",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "dispatch_turn",
                columns: table => new
                {
                    Scope = table.Column<string>(type: "text", nullable: false),
                    Group = table.Column<string>(type: "text", nullable: false),
                    Last = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_dispatch_turn", x => new { x.Scope, x.Group });
                });

            migrationBuilder.CreateTable(
                name: "spending_period",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Scope = table.Column<string>(type: "text", nullable: false),
                    App = table.Column<string>(type: "text", nullable: false),
                    Start = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    End = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Limit = table.Column<decimal>(type: "numeric(20,8)", precision: 20, scale: 8, nullable: false),
                    Held = table.Column<decimal>(type: "numeric(20,8)", precision: 20, scale: 8, nullable: false),
                    Settled = table.Column<decimal>(type: "numeric(20,8)", precision: 20, scale: 8, nullable: false),
                    Renewal = table.Column<decimal>(type: "numeric(20,8)", precision: 20, scale: 8, nullable: true),
                    Paused = table.Column<bool>(type: "boolean", nullable: false),
                    Freeze = table.Column<string>(type: "text", nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_spending_period", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "spending_hold",
                columns: table => new
                {
                    DispatchId = table.Column<Guid>(type: "uuid", nullable: false),
                    Attempt = table.Column<int>(type: "integer", nullable: false),
                    Period = table.Column<Guid>(type: "uuid", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(20,8)", precision: 20, scale: 8, nullable: false),
                    Price = table.Column<string>(type: "text", nullable: false),
                    Created = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Outcome = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_spending_hold", x => new { x.DispatchId, x.Attempt });
                    table.ForeignKey(
                        name: "FK_spending_hold_spending_period_Period",
                        column: x => x.Period,
                        principalTable: "spending_period",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_spending_hold_whatsapp_attempt_DispatchId_Attempt",
                        columns: x => new { x.DispatchId, x.Attempt },
                        principalTable: "whatsapp_attempt",
                        principalColumns: new[] { "DispatchId", "Number" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "spending_ledger",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Period = table.Column<Guid>(type: "uuid", nullable: false),
                    Operation = table.Column<string>(type: "text", nullable: false),
                    Actor = table.Column<string>(type: "text", nullable: false),
                    Reason = table.Column<string>(type: "text", nullable: false),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    Digest = table.Column<string>(type: "text", nullable: true),
                    DispatchId = table.Column<Guid>(type: "uuid", nullable: true),
                    Attempt = table.Column<int>(type: "integer", nullable: true),
                    Price = table.Column<string>(type: "text", nullable: true),
                    AllocationDelta = table.Column<decimal>(type: "numeric(20,8)", precision: 20, scale: 8, nullable: false),
                    HeldDelta = table.Column<decimal>(type: "numeric(20,8)", precision: 20, scale: 8, nullable: false),
                    SettledDelta = table.Column<decimal>(type: "numeric(20,8)", precision: 20, scale: 8, nullable: false),
                    Before = table.Column<decimal>(type: "numeric(20,8)", precision: 20, scale: 8, nullable: false),
                    After = table.Column<decimal>(type: "numeric(20,8)", precision: 20, scale: 8, nullable: false),
                    Recorded = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Alerts = table.Column<int[]>(type: "integer[]", nullable: false),
                    Receipt = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_spending_ledger", x => x.Id);
                    table.ForeignKey(
                        name: "FK_spending_ledger_spending_period_Period",
                        column: x => x.Period,
                        principalTable: "spending_period",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_message_processing_history_message_id_message_type",
                table: "message_processing_history",
                columns: new[] { "message_id", "message_type" },
                unique: true,
                filter: "\"DispatchScope\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "ux_processing_scope",
                table: "message_processing_history",
                columns: new[] { "DispatchScope", "application_id", "tenant_id", "message_type", "message_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_contact_fact_Scope_App_Tenant_Reference",
                table: "contact_fact",
                columns: new[] { "Scope", "App", "Tenant", "Reference" });

            migrationBuilder.CreateIndex(
                name: "IX_contact_fact_Scope_Recipient_Kind",
                table: "contact_fact",
                columns: new[] { "Scope", "Recipient", "Kind" });

            migrationBuilder.CreateIndex(
                name: "IX_dispatch_ready_Scope_Due_App_Merchant",
                table: "dispatch_ready",
                columns: new[] { "Scope", "Due", "App", "Merchant" });

            migrationBuilder.CreateIndex(
                name: "IX_spending_hold_Period_Outcome_Created",
                table: "spending_hold",
                columns: new[] { "Period", "Outcome", "Created" });

            migrationBuilder.CreateIndex(
                name: "IX_spending_ledger_Period_Id",
                table: "spending_ledger",
                columns: new[] { "Period", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_spending_ledger_Period_Operation",
                table: "spending_ledger",
                columns: new[] { "Period", "Operation" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_spending_period_Scope_App_Start",
                table: "spending_period",
                columns: new[] { "Scope", "App", "Start" },
                unique: true);
            migrationBuilder.Sql("""
                ALTER TABLE spending_period ADD CONSTRAINT valid_period
                    CHECK ("End" > "Start" AND "Held" >= 0 AND "Limit" >= 0);
                ALTER TABLE spending_period ADD CONSTRAINT disjoint_periods
                    EXCLUDE USING gist (int8range(hashtextextended("Scope" || ':' || "App", 0),
                        hashtextextended("Scope" || ':' || "App", 0), '[]') WITH &&,
                        tstzrange("Start", "End", '[)') WITH &&);
                CREATE FUNCTION reject_ledger_edit() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN RAISE EXCEPTION 'Ledger is append only'; END $$;
                CREATE TRIGGER immutable_ledger BEFORE UPDATE OR DELETE ON spending_ledger
                    FOR EACH ROW EXECUTE FUNCTION reject_ledger_edit();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "contact_fact");

            migrationBuilder.DropTable(
                name: "dispatch_permit");

            migrationBuilder.DropTable(
                name: "dispatch_ready");

            migrationBuilder.DropTable(
                name: "dispatch_turn");

            migrationBuilder.DropTable(
                name: "spending_hold");

            migrationBuilder.DropTable(
                name: "spending_ledger");

            migrationBuilder.Sql("DROP FUNCTION reject_ledger_edit()");
            migrationBuilder.DropTable(
                name: "spending_period");

            migrationBuilder.DropIndex(
                name: "IX_message_processing_history_message_id_message_type",
                table: "message_processing_history");

            migrationBuilder.DropIndex(
                name: "ux_processing_scope",
                table: "message_processing_history");

            migrationBuilder.RenameIndex(name: "ux_compat_global",
                newName: "IX_message_processing_history_message_id_message_type", table: "message_processing_history");

            migrationBuilder.RenameIndex(name: "ux_compat_product",
                newName: "ux_processing_scope", table: "message_processing_history");

            migrationBuilder.DropColumn(
                name: "DispatchScope",
                table: "message_processing_history");

            migrationBuilder.DropColumn(
                name: "Billable",
                table: "delivery_inbox");

        }
    }
}
