using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class DeliveryRecovery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "delivery_link",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ParentId = table.Column<Guid>(type: "uuid", nullable: false),
                    PreviewId = table.Column<Guid>(type: "uuid", nullable: false),
                    Scope = table.Column<string>(type: "text", nullable: false),
                    Actor = table.Column<string>(type: "text", nullable: false),
                    Reason = table.Column<string>(type: "text", nullable: false),
                    Acknowledged = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    State = table.Column<string>(type: "text", nullable: false),
                    Due = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_delivery_link", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "sender_incident",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Scope = table.Column<string>(type: "text", nullable: false),
                    Sender = table.Column<string>(type: "text", nullable: false),
                    Code = table.Column<int>(type: "integer", nullable: false),
                    Opened = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Resumed = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Actor = table.Column<string>(type: "text", nullable: true),
                    Reason = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sender_incident", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_whatsapp_attempt_NextEligibleAt",
                table: "whatsapp_attempt",
                column: "NextEligibleAt");

            migrationBuilder.CreateIndex(
                name: "IX_delivery_link_ParentId",
                table: "delivery_link",
                column: "ParentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_delivery_link_PreviewId",
                table: "delivery_link",
                column: "PreviewId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_delivery_link_Scope_State_Due",
                table: "delivery_link",
                columns: new[] { "Scope", "State", "Due" });

            migrationBuilder.CreateIndex(
                name: "IX_sender_incident_Scope_Sender",
                table: "sender_incident",
                columns: new[] { "Scope", "Sender" },
                unique: true,
                filter: "\"Resumed\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "delivery_link");

            migrationBuilder.DropTable(
                name: "sender_incident");

            migrationBuilder.DropIndex(
                name: "IX_whatsapp_attempt_NextEligibleAt",
                table: "whatsapp_attempt");
        }
    }
}
