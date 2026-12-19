using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class DeliveryInbox : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "delivery_inbox",
                columns: table => new
                {
                    Id = table.Column<string>(type: "text", nullable: false),
                    Scope = table.Column<string>(type: "text", nullable: false),
                    Sender = table.Column<string>(type: "text", nullable: true),
                    ProviderId = table.Column<string>(type: "text", nullable: true),
                    Reference = table.Column<Guid>(type: "uuid", nullable: true),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    Code = table.Column<int>(type: "integer", nullable: true),
                    ProviderTime = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Received = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Match = table.Column<string>(type: "text", nullable: false),
                    DispatchId = table.Column<Guid>(type: "uuid", nullable: true),
                    Attempt = table.Column<int>(type: "integer", nullable: true),
                    Due = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Alerted = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_delivery_inbox", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "delivery_outbox",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DispatchId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    Scope = table.Column<string>(type: "text", nullable: false),
                    Application = table.Column<string>(type: "text", nullable: false),
                    Payload = table.Column<string>(type: "text", nullable: false),
                    Due = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Published = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Tries = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_delivery_outbox", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "delivery_review",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DispatchId = table.Column<Guid>(type: "uuid", nullable: false),
                    Actor = table.Column<string>(type: "text", nullable: false),
                    Reason = table.Column<string>(type: "text", nullable: false),
                    Action = table.Column<string>(type: "text", nullable: false),
                    At = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_delivery_review", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "delivery_view",
                columns: table => new
                {
                    DispatchId = table.Column<Guid>(type: "uuid", nullable: false),
                    State = table.Column<string>(type: "text", nullable: false),
                    Reason = table.Column<string>(type: "text", nullable: true),
                    Conflict = table.Column<bool>(type: "boolean", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    SourceVersion = table.Column<int>(type: "integer", nullable: false),
                    Updated = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_delivery_view", x => x.DispatchId);
                    table.ForeignKey(
                        name: "FK_delivery_view_whatsapp_dispatch_DispatchId",
                        column: x => x.DispatchId,
                        principalTable: "whatsapp_dispatch",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_delivery_inbox_DispatchId_ProviderTime",
                table: "delivery_inbox",
                columns: new[] { "DispatchId", "ProviderTime" });

            migrationBuilder.CreateIndex(
                name: "IX_delivery_inbox_Scope_Match_Due",
                table: "delivery_inbox",
                columns: new[] { "Scope", "Match", "Due" });

            migrationBuilder.CreateIndex(
                name: "IX_delivery_inbox_Scope_ProviderId_Sender",
                table: "delivery_inbox",
                columns: new[] { "Scope", "ProviderId", "Sender" });

            migrationBuilder.CreateIndex(
                name: "IX_delivery_outbox_DispatchId_Version",
                table: "delivery_outbox",
                columns: new[] { "DispatchId", "Version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_delivery_outbox_Scope_Published_Due",
                table: "delivery_outbox",
                columns: new[] { "Scope", "Published", "Due" });

            migrationBuilder.CreateIndex(
                name: "IX_delivery_review_DispatchId_At",
                table: "delivery_review",
                columns: new[] { "DispatchId", "At" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "delivery_inbox");

            migrationBuilder.DropTable(
                name: "delivery_outbox");

            migrationBuilder.DropTable(
                name: "delivery_review");

            migrationBuilder.DropTable(
                name: "delivery_view");
        }
    }
}
