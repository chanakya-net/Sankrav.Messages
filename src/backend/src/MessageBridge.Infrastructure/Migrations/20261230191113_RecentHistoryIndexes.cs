using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261230191113_RecentHistoryIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_report_row_Scope_Events_Submitted_Dispatch_Day",
            table: "report_row",
            columns: new[] { "Scope", "Events", "Submitted", "Dispatch", "Day" });

        migrationBuilder.CreateIndex(
            name: "IX_delivery_review_At_All",
            table: "delivery_review",
            column: "At");

        migrationBuilder.CreateIndex(
            name: "IX_contact_fact_Scope_Recorded",
            table: "contact_fact",
            columns: new[] { "Scope", "Recorded" });

        migrationBuilder.CreateIndex(
            name: "IX_AuditEntry_Scope_At",
            table: "AuditEntry",
            columns: new[] { "Scope", "At" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_report_row_Scope_Events_Submitted_Dispatch_Day",
            table: "report_row");

        migrationBuilder.DropIndex(
            name: "IX_delivery_review_At_All",
            table: "delivery_review");

        migrationBuilder.DropIndex(
            name: "IX_contact_fact_Scope_Recorded",
            table: "contact_fact");

        migrationBuilder.DropIndex(
            name: "IX_AuditEntry_Scope_At",
            table: "AuditEntry");
    }
}
