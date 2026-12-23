using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261223130517_ApplicationLimits : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "SettingsVersion",
            table: "Product",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.CreateIndex(
            name: "IX_whatsapp_dispatch_Scope_ApplicationId_Id",
            table: "whatsapp_dispatch",
            columns: new[] { "Scope", "ApplicationId", "Id" });

        migrationBuilder.CreateIndex(
            name: "IX_whatsapp_attempt_StartedAt_DispatchId",
            table: "whatsapp_attempt",
            columns: new[] { "StartedAt", "DispatchId" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_whatsapp_dispatch_Scope_ApplicationId_Id",
            table: "whatsapp_dispatch");

        migrationBuilder.DropIndex(
            name: "IX_whatsapp_attempt_StartedAt_DispatchId",
            table: "whatsapp_attempt");

        migrationBuilder.DropColumn(
            name: "SettingsVersion",
            table: "Product");
    }
}
