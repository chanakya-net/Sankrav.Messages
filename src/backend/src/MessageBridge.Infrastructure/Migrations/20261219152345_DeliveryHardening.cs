using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class DeliveryHardening : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Legacy",
                table: "whatsapp_dispatch",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "ProjectionDue",
                table: "whatsapp_dispatch",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "TemplateLocale",
                table: "delivery_inbox",
                type: "text",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE whatsapp_dispatch SET "Legacy" = true, "ProjectionDue" = true;
                CREATE INDEX ix_audit_scope_reference ON "AuditEntry" ("Scope", ("Id"::text));
                CREATE FUNCTION mark_delivery_due() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    NEW."ProjectionDue" := true;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER delivery_changed BEFORE INSERT OR UPDATE OF "Version" ON whatsapp_dispatch
                FOR EACH ROW EXECUTE FUNCTION mark_delivery_due();
                CREATE FUNCTION wake_waiting_callbacks() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    UPDATE delivery_inbox SET "Due" = now() WHERE "Match" = 'Waiting' AND "Sender" = NEW."SenderId"
                        AND ("ProviderId" = NEW."ProviderId" OR "Reference" = NEW."CallbackReference");
                    RETURN NEW;
                END $$;
                CREATE INDEX ix_waiting_reference ON delivery_inbox ("Reference") WHERE "Match" = 'Waiting';
                CREATE INDEX ix_waiting_provider ON delivery_inbox ("Sender","ProviderId") WHERE "Match" = 'Waiting';
                CREATE TRIGGER delivery_receipt AFTER INSERT OR UPDATE OF "ProviderId" ON whatsapp_attempt
                FOR EACH ROW EXECUTE FUNCTION wake_waiting_callbacks();
                """);

            migrationBuilder.CreateIndex(
                name: "IX_whatsapp_dispatch_Scope_ProjectionDue_Id",
                table: "whatsapp_dispatch",
                columns: new[] { "Scope", "ProjectionDue", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_whatsapp_dispatch_Scope_TransactionReference",
                table: "whatsapp_dispatch",
                columns: new[] { "Scope", "TransactionReference" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER delivery_receipt ON whatsapp_attempt;
                DROP FUNCTION wake_waiting_callbacks();
                DROP TRIGGER delivery_changed ON whatsapp_dispatch;
                DROP FUNCTION mark_delivery_due();
                DROP INDEX ix_audit_scope_reference, ix_waiting_reference, ix_waiting_provider;
                """);
            migrationBuilder.DropIndex(
                name: "IX_whatsapp_dispatch_Scope_ProjectionDue_Id",
                table: "whatsapp_dispatch");

            migrationBuilder.DropIndex(
                name: "IX_whatsapp_dispatch_Scope_TransactionReference",
                table: "whatsapp_dispatch");

            migrationBuilder.DropColumn(
                name: "Legacy",
                table: "whatsapp_dispatch");

            migrationBuilder.DropColumn(
                name: "ProjectionDue",
                table: "whatsapp_dispatch");

            migrationBuilder.DropColumn(
                name: "TemplateLocale",
                table: "delivery_inbox");
        }
    }
}
