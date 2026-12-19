using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ReportingAndClose : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "provider_statement",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Scope = table.Column<string>(type: "text", nullable: false),
                    Application = table.Column<string>(type: "text", nullable: false),
                    Month = table.Column<DateOnly>(type: "date", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    Fingerprint = table.Column<string>(type: "text", nullable: false),
                    Source = table.Column<string>(type: "text", nullable: false),
                    Actor = table.Column<string>(type: "text", nullable: false),
                    Recorded = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Ledger = table.Column<decimal>(type: "numeric(20,8)", precision: 20, scale: 8, nullable: false),
                    Pending = table.Column<decimal>(type: "numeric(20,8)", precision: 20, scale: 8, nullable: false),
                    Variance = table.Column<decimal>(type: "numeric(20,8)", precision: 20, scale: 8, nullable: false),
                    Payable = table.Column<decimal>(type: "numeric(20,8)", precision: 20, scale: 8, nullable: false),
                    Frozen = table.Column<bool>(type: "boolean", nullable: false),
                    ReleasedBy = table.Column<string>(type: "text", nullable: true),
                    Released = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Reason = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_provider_statement", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "report_change",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Scope = table.Column<string>(type: "text", nullable: false),
                    Dispatch = table.Column<Guid>(type: "uuid", nullable: false),
                    At = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_report_change", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "report_checkpoint",
                columns: table => new
                {
                    Scope = table.Column<string>(type: "text", nullable: false),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    AsOf = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Oldest = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_report_checkpoint", x => x.Scope);
                });

            migrationBuilder.CreateTable(
                name: "report_row",
                columns: table => new
                {
                    Scope = table.Column<string>(type: "text", nullable: false),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    Dispatch = table.Column<Guid>(type: "uuid", nullable: false),
                    Events = table.Column<bool>(type: "boolean", nullable: false),
                    Day = table.Column<DateOnly>(type: "date", nullable: false),
                    Until = table.Column<long>(type: "bigint", nullable: true),
                    Retired = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Submitted = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Application = table.Column<string>(type: "text", nullable: false),
                    Tenant = table.Column<string>(type: "text", nullable: false),
                    Correlation = table.Column<string>(type: "text", nullable: true),
                    Revision = table.Column<string>(type: "text", nullable: true),
                    Market = table.Column<string>(type: "text", nullable: true),
                    Processing = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false),
                    Reason = table.Column<string>(type: "text", nullable: true),
                    Conflict = table.Column<bool>(type: "boolean", nullable: false),
                    Requested = table.Column<int>(type: "integer", nullable: false),
                    Accepted = table.Column<int>(type: "integer", nullable: false),
                    Sent = table.Column<int>(type: "integer", nullable: false),
                    Delivered = table.Column<int>(type: "integer", nullable: false),
                    Read = table.Column<int>(type: "integer", nullable: false),
                    Failed = table.Column<int>(type: "integer", nullable: false),
                    Pending = table.Column<int>(type: "integer", nullable: false),
                    Unknown = table.Column<int>(type: "integer", nullable: false),
                    Blocked = table.Column<int>(type: "integer", nullable: false),
                    Suppressed = table.Column<int>(type: "integer", nullable: false),
                    Retries = table.Column<int>(type: "integer", nullable: false),
                    Unpriced = table.Column<int>(type: "integer", nullable: false),
                    Estimate = table.Column<decimal>(type: "numeric(20,8)", precision: 20, scale: 8, nullable: false),
                    Settled = table.Column<decimal>(type: "numeric(20,8)", precision: 20, scale: 8, nullable: false),
                    Held = table.Column<decimal>(type: "numeric(20,8)", precision: 20, scale: 8, nullable: false),
                    Detail = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_report_row", x => new { x.Scope, x.Dispatch, x.Generation, x.Events, x.Day });
                });

            migrationBuilder.CreateIndex(
                name: "IX_provider_statement_Scope_Month_Application_Revision",
                table: "provider_statement",
                columns: new[] { "Scope", "Month", "Application", "Revision" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_report_change_Scope_Id",
                table: "report_change",
                columns: new[] { "Scope", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_report_row_Retired",
                table: "report_row",
                column: "Retired");

            migrationBuilder.CreateIndex(
                name: "IX_report_row_Scope_Application_Correlation",
                table: "report_row",
                columns: new[] { "Scope", "Application", "Correlation" });

            migrationBuilder.CreateIndex(
                name: "IX_report_row_Scope_Application_Tenant_Submitted_Dispatch",
                table: "report_row",
                columns: new[] { "Scope", "Application", "Tenant", "Submitted", "Dispatch" });

            migrationBuilder.CreateIndex(
                name: "IX_report_row_Scope_Events_Day_Dispatch",
                table: "report_row",
                columns: new[] { "Scope", "Events", "Day", "Dispatch" });

            migrationBuilder.Sql("""
                CREATE FUNCTION public.mark_report_change() RETURNS trigger
                LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
                DECLARE target uuid;
                BEGIN
                  target := (to_jsonb(NEW)->>TG_ARGV[0])::uuid;
                  IF target IS NOT NULL THEN
                    INSERT INTO public.report_change ("Scope","Dispatch","At")
                      SELECT "Scope","Id",clock_timestamp() FROM public.whatsapp_dispatch
                      WHERE "Id"=target AND "Scope" IS NOT NULL;
                  END IF;
                  RETURN NEW;
                END $$;
                REVOKE ALL ON FUNCTION public.mark_report_change() FROM PUBLIC;
                CREATE TRIGGER report_changed AFTER INSERT OR UPDATE ON whatsapp_dispatch FOR EACH ROW EXECUTE FUNCTION public.mark_report_change('Id');
                CREATE TRIGGER report_changed AFTER INSERT OR UPDATE ON whatsapp_attempt FOR EACH ROW EXECUTE FUNCTION public.mark_report_change('DispatchId');
                CREATE TRIGGER report_changed AFTER INSERT OR UPDATE ON delivery_inbox FOR EACH ROW EXECUTE FUNCTION public.mark_report_change('DispatchId');
                CREATE TRIGGER report_changed AFTER INSERT OR UPDATE ON delivery_view FOR EACH ROW EXECUTE FUNCTION public.mark_report_change('DispatchId');
                CREATE TRIGGER report_changed AFTER INSERT OR UPDATE ON spending_hold FOR EACH ROW EXECUTE FUNCTION public.mark_report_change('DispatchId');
                CREATE TRIGGER report_changed AFTER INSERT OR UPDATE ON spending_ledger FOR EACH ROW EXECUTE FUNCTION public.mark_report_change('DispatchId');
                CREATE TRIGGER report_changed AFTER INSERT OR UPDATE ON delivery_link FOR EACH ROW EXECUTE FUNCTION public.mark_report_change('ParentId');
                INSERT INTO report_change ("Scope","Dispatch","At")
                    SELECT "Scope","Id",now() FROM whatsapp_dispatch WHERE "Scope" IS NOT NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER report_changed ON whatsapp_dispatch;
                DROP TRIGGER report_changed ON whatsapp_attempt;
                DROP TRIGGER report_changed ON delivery_inbox;
                DROP TRIGGER report_changed ON delivery_view;
                DROP TRIGGER report_changed ON spending_hold;
                DROP TRIGGER report_changed ON spending_ledger;
                DROP TRIGGER report_changed ON delivery_link;
                DROP FUNCTION public.mark_report_change();
                """);
            migrationBuilder.DropTable(
                name: "provider_statement");

            migrationBuilder.DropTable(
                name: "report_change");

            migrationBuilder.DropTable(
                name: "report_checkpoint");

            migrationBuilder.DropTable(
                name: "report_row");
        }
    }
}
