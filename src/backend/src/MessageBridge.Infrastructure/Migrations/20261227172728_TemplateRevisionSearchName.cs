using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261227172728_TemplateRevisionSearchName : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Name",
            table: "Revision",
            type: "text",
            nullable: false,
            defaultValue: "");
        migrationBuilder.Sql("UPDATE \"Revision\" SET \"Name\" = COALESCE(\"Content\"::jsonb ->> 'Name', '')");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "Name",
            table: "Revision");
    }
}
