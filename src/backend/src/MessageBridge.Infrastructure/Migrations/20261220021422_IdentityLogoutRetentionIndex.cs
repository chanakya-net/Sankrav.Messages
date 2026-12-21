using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261220021422_IdentityLogoutRetentionIndex : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_IdentityLogoutInbox_Scope_Received",
            table: "IdentityLogoutInbox",
            columns: new[] { "Scope", "Received" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_IdentityLogoutInbox_Scope_Received",
            table: "IdentityLogoutInbox");
    }
}
