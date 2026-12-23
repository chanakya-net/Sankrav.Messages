using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261223081952_PublisherActivation : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "IdentityActivation",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Scope = table.Column<string>(type: "text", nullable: false),
                Issuer = table.Column<string>(type: "text", nullable: false),
                Product = table.Column<string>(type: "text", nullable: false),
                ClientId = table.Column<string>(type: "text", nullable: false),
                Generation = table.Column<long>(type: "bigint", nullable: false),
                Subject = table.Column<string>(type: "text", nullable: false),
                Sid = table.Column<string>(type: "text", nullable: false),
                Expires = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Approved = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Linked = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Verified = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Reported = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Ended = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_IdentityActivation", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_IdentityActivation_Scope_Expires",
            table: "IdentityActivation",
            columns: new[] { "Scope", "Expires" });

        migrationBuilder.CreateIndex(
            name: "IX_IdentityActivation_Scope_Issuer_Product_ClientId_Generation~",
            table: "IdentityActivation",
            columns: new[] { "Scope", "Issuer", "Product", "ClientId", "Generation", "Subject" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "IdentityActivation");
    }
}
