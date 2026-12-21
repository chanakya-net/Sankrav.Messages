using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class WhatsAppDispatchEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "application_id",
                table: "message_processing_history",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "correlation_id",
                table: "message_processing_history",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "tenant_id",
                table: "message_processing_history",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<uint>(
                name: "xmin",
                table: "message_processing_history",
                type: "xid",
                rowVersion: true,
                nullable: false,
                defaultValue: 0u);

            migrationBuilder.CreateTable(
                name: "whatsapp_dispatch",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProcessingId = table.Column<Guid>(type: "uuid", nullable: false),
                    ApplicationId = table.Column<string>(type: "text", nullable: false),
                    TenantId = table.Column<string>(type: "text", nullable: false),
                    TransactionReference = table.Column<string>(type: "text", nullable: false),
                    DestinationDigest = table.Column<string>(type: "text", nullable: false),
                    TemplateRevision = table.Column<string>(type: "text", nullable: false),
                    Locale = table.Column<string>(type: "text", nullable: false),
                    Policy = table.Column<string>(type: "text", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    State = table.Column<string>(type: "text", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_whatsapp_dispatch", x => x.Id);
                    table.ForeignKey(
                        name: "FK_whatsapp_dispatch_message_processing_history_ProcessingId",
                        column: x => x.ProcessingId,
                        principalTable: "message_processing_history",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "whatsapp_attempt",
                columns: table => new
                {
                    DispatchId = table.Column<Guid>(type: "uuid", nullable: false),
                    Number = table.Column<int>(type: "integer", nullable: false),
                    CallbackReference = table.Column<Guid>(type: "uuid", nullable: false),
                    SenderId = table.Column<string>(type: "text", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LeaseUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    NextEligibleAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Result = table.Column<string>(type: "text", nullable: false),
                    ProviderId = table.Column<string>(type: "text", nullable: true),
                    AcceptedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ProviderStatus = table.Column<string>(type: "text", nullable: true),
                    ErrorCode = table.Column<string>(type: "text", nullable: true),
                    ProviderCode = table.Column<int>(type: "integer", nullable: true),
                    ProviderSubcode = table.Column<int>(type: "integer", nullable: true),
                    TraceReference = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_whatsapp_attempt", x => new { x.DispatchId, x.Number });
                    table.ForeignKey(
                        name: "FK_whatsapp_attempt_whatsapp_dispatch_DispatchId",
                        column: x => x.DispatchId,
                        principalTable: "whatsapp_dispatch",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "whatsapp_retry_payload",
                columns: table => new
                {
                    DispatchId = table.Column<Guid>(type: "uuid", nullable: false),
                    Ciphertext = table.Column<byte[]>(type: "bytea", nullable: false),
                    KeyVersion = table.Column<int>(type: "integer", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_whatsapp_retry_payload", x => x.DispatchId);
                    table.ForeignKey(
                        name: "FK_whatsapp_retry_payload_whatsapp_dispatch_DispatchId",
                        column: x => x.DispatchId,
                        principalTable: "whatsapp_dispatch",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ux_processing_scope",
                table: "message_processing_history",
                columns: new[] { "application_id", "tenant_id", "message_type", "message_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_whatsapp_attempt_CallbackReference",
                table: "whatsapp_attempt",
                column: "CallbackReference",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_whatsapp_attempt_SenderId_ProviderId",
                table: "whatsapp_attempt",
                columns: new[] { "SenderId", "ProviderId" },
                unique: true,
                filter: "\"ProviderId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_whatsapp_dispatch_ProcessingId",
                table: "whatsapp_dispatch",
                column: "ProcessingId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_whatsapp_retry_payload_ExpiresAt",
                table: "whatsapp_retry_payload",
                column: "ExpiresAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "whatsapp_attempt");

            migrationBuilder.DropTable(
                name: "whatsapp_retry_payload");

            migrationBuilder.DropTable(
                name: "whatsapp_dispatch");

            migrationBuilder.DropIndex(
                name: "ux_processing_scope",
                table: "message_processing_history");

            migrationBuilder.DropColumn(
                name: "application_id",
                table: "message_processing_history");

            migrationBuilder.DropColumn(
                name: "correlation_id",
                table: "message_processing_history");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "message_processing_history");

            migrationBuilder.DropColumn(
                name: "xmin",
                table: "message_processing_history");
        }
    }
}
