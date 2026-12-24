using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261224105640_ApplicationPricing : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "PricingOnly",
            table: "spending_period",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<decimal>(
            name: "Cost",
            table: "spending_hold",
            type: "numeric(20,8)",
            precision: 20,
            scale: 8,
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "CostTax",
            table: "spending_hold",
            type: "numeric(20,8)",
            precision: 20,
            scale: 8,
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "AuthenticationPrice",
            table: "Product",
            type: "numeric(20,8)",
            precision: 20,
            scale: 8,
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "MarketingPrice",
            table: "Product",
            type: "numeric(20,8)",
            precision: 20,
            scale: 8,
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "UtilityPrice",
            table: "Product",
            type: "numeric(20,8)",
            precision: 20,
            scale: 8,
            nullable: true);

        migrationBuilder.CreateTable(
            name: "meta_rate",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                Scope = table.Column<string>(type: "text", nullable: false),
                Prefix = table.Column<string>(type: "text", nullable: false),
                Category = table.Column<string>(type: "text", nullable: false),
                Price = table.Column<decimal>(type: "numeric(20,8)", precision: 20, scale: 8, nullable: false),
                TaxPercent = table.Column<decimal>(type: "numeric(20,8)", precision: 20, scale: 8, nullable: false),
                Start = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Actor = table.Column<string>(type: "text", nullable: false),
                Reason = table.Column<string>(type: "text", nullable: false),
                Recorded = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_meta_rate", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_meta_rate_Scope_Prefix_Category_Start",
            table: "meta_rate",
            columns: new[] { "Scope", "Prefix", "Category", "Start" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "meta_rate");

        migrationBuilder.DropColumn(
            name: "PricingOnly",
            table: "spending_period");

        migrationBuilder.DropColumn(
            name: "Cost",
            table: "spending_hold");

        migrationBuilder.DropColumn(
            name: "CostTax",
            table: "spending_hold");

        migrationBuilder.DropColumn(
            name: "AuthenticationPrice",
            table: "Product");

        migrationBuilder.DropColumn(
            name: "MarketingPrice",
            table: "Product");

        migrationBuilder.DropColumn(
            name: "UtilityPrice",
            table: "Product");
    }
}
