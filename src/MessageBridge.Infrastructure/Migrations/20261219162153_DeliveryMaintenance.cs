using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class DeliveryMaintenance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "Created",
                table: "delivery_outbox",
                type: "timestamp with time zone",
                nullable: false,
                defaultValueSql: "now()");

            migrationBuilder.Sql("""
                UPDATE delivery_outbox SET "Created" = COALESCE(("Payload"::jsonb ->> 'OccurredAtUtc')::timestamptz, "Due");
                ALTER TABLE delivery_outbox ALTER COLUMN "Created" DROP DEFAULT;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_whatsapp_attempt_LeaseUntil",
                table: "whatsapp_attempt",
                column: "LeaseUntil",
                filter: "\"Result\" = 'Submitting'");

            migrationBuilder.CreateIndex(
                name: "IX_delivery_review_At",
                table: "delivery_review",
                column: "At",
                filter: "\"Action\" = 'Preview'");

            migrationBuilder.CreateIndex(
                name: "IX_delivery_outbox_Published",
                table: "delivery_outbox",
                column: "Published",
                filter: "\"Published\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_delivery_outbox_Scope_Created",
                table: "delivery_outbox",
                columns: new[] { "Scope", "Created" },
                filter: "\"Published\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_delivery_inbox_Received",
                table: "delivery_inbox",
                column: "Received",
                filter: "\"Match\" = 'Scheduled'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_whatsapp_attempt_LeaseUntil",
                table: "whatsapp_attempt");

            migrationBuilder.DropIndex(
                name: "IX_delivery_review_At",
                table: "delivery_review");

            migrationBuilder.DropIndex(
                name: "IX_delivery_outbox_Published",
                table: "delivery_outbox");

            migrationBuilder.DropIndex(
                name: "IX_delivery_outbox_Scope_Created",
                table: "delivery_outbox");

            migrationBuilder.DropIndex(
                name: "IX_delivery_inbox_Received",
                table: "delivery_inbox");

            migrationBuilder.DropColumn(
                name: "Created",
                table: "delivery_outbox");
        }
    }
}
