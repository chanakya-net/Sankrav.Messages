using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261227170022_BoundWebhookInboxCleanup : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_delivery_inbox_Received",
            table: "delivery_inbox");

        migrationBuilder.CreateIndex(
            name: "IX_delivery_inbox_Received",
            table: "delivery_inbox",
            column: "Received",
            filter: "\"Match\" IN ('Scheduled', 'Quarantined')");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_delivery_inbox_Received",
            table: "delivery_inbox");

        migrationBuilder.CreateIndex(
            name: "IX_delivery_inbox_Received",
            table: "delivery_inbox",
            column: "Received",
            filter: "\"Match\" = 'Scheduled'");
    }
}
