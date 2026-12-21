using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class UtilityCatalog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Conflicts",
                table: "whatsapp_dispatch",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "GrantEpoch",
                table: "whatsapp_dispatch",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "GrantId",
                table: "whatsapp_dispatch",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ObjectVersion",
                table: "whatsapp_dispatch",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PrepareUntil",
                table: "whatsapp_dispatch",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Reason",
                table: "whatsapp_dispatch",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RequestDigest",
                table: "whatsapp_dispatch",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RevisionId",
                table: "whatsapp_dispatch",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Scope",
                table: "whatsapp_dispatch",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "SimulatedHold",
                table: "whatsapp_dispatch",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Variant",
                table: "whatsapp_dispatch",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AuditEntry",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Scope = table.Column<string>(type: "text", nullable: false),
                    Actor = table.Column<string>(type: "text", nullable: false),
                    Action = table.Column<string>(type: "text", nullable: false),
                    RevisionId = table.Column<Guid>(type: "uuid", nullable: true),
                    ApplicationId = table.Column<string>(type: "text", nullable: true),
                    Before = table.Column<Guid>(type: "uuid", nullable: true),
                    After = table.Column<Guid>(type: "uuid", nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: true),
                    Reason = table.Column<string>(type: "text", nullable: true),
                    At = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AuditEntry", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "MediaPreparation",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DispatchId = table.Column<Guid>(type: "uuid", nullable: false),
                    Sender = table.Column<string>(type: "text", nullable: false),
                    Digest = table.Column<string>(type: "text", nullable: false),
                    MediaId = table.Column<string>(type: "text", nullable: true),
                    Expires = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    State = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MediaPreparation", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MediaPreparation_whatsapp_dispatch_DispatchId",
                        column: x => x.DispatchId,
                        principalTable: "whatsapp_dispatch",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "OperatorAccount",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Scope = table.Column<string>(type: "text", nullable: false),
                    Login = table.Column<string>(type: "text", nullable: false),
                    PasswordHash = table.Column<string>(type: "text", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    Failures = table.Column<int>(type: "integer", nullable: false),
                    LockedUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OperatorAccount", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Product",
                columns: table => new
                {
                    Scope = table.Column<string>(type: "text", nullable: false),
                    ApplicationId = table.Column<string>(type: "text", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    Tenants = table.Column<string[]>(type: "text[]", nullable: false),
                    Prefixes = table.Column<string[]>(type: "text[]", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Product", x => new { x.Scope, x.ApplicationId });
                });

            migrationBuilder.CreateTable(
                name: "Revision",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Scope = table.Column<string>(type: "text", nullable: false),
                    Key = table.Column<string>(type: "text", nullable: false),
                    Locale = table.Column<string>(type: "text", nullable: false),
                    Variant = table.Column<string>(type: "text", nullable: false),
                    Number = table.Column<int>(type: "integer", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    ProviderName = table.Column<string>(type: "text", nullable: false),
                    ProviderId = table.Column<string>(type: "text", nullable: true),
                    Status = table.Column<string>(type: "text", nullable: false),
                    Category = table.Column<string>(type: "text", nullable: true),
                    Reason = table.Column<string>(type: "text", nullable: true),
                    Stop = table.Column<string>(type: "text", nullable: true),
                    Changed = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Observed = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    NextSync = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Content = table.Column<string>(type: "text", nullable: false),
                    Sample = table.Column<byte[]>(type: "bytea", nullable: true),
                    SampleType = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Revision", x => x.Id);
                    table.UniqueConstraint("AK_Revision_Scope_Id", x => new { x.Scope, x.Id });
                    table.UniqueConstraint("AK_Revision_Scope_Key_Locale_Variant_Id", x => new { x.Scope, x.Key, x.Locale, x.Variant, x.Id });
                });

            migrationBuilder.CreateTable(
                name: "OperatorSession",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AccountId = table.Column<Guid>(type: "uuid", nullable: false),
                    Issued = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastSeen = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Expires = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Revoked = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OperatorSession", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OperatorSession_OperatorAccount_AccountId",
                        column: x => x.AccountId,
                        principalTable: "OperatorAccount",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RegisteredFile",
                columns: table => new
                {
                    Scope = table.Column<string>(type: "text", nullable: false),
                    ApplicationId = table.Column<string>(type: "text", nullable: false),
                    TenantId = table.Column<string>(type: "text", nullable: false),
                    ObjectRef = table.Column<string>(type: "text", nullable: false),
                    ETag = table.Column<string>(type: "text", nullable: false),
                    Sha256 = table.Column<string>(type: "text", nullable: false),
                    Mime = table.Column<string>(type: "text", nullable: false),
                    Filename = table.Column<string>(type: "text", nullable: false),
                    Length = table.Column<long>(type: "bigint", nullable: false),
                    Expires = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Clean = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RegisteredFile", x => new { x.Scope, x.ApplicationId, x.TenantId, x.ObjectRef });
                    table.ForeignKey(
                        name: "FK_RegisteredFile_Product_Scope_ApplicationId",
                        columns: x => new { x.Scope, x.ApplicationId },
                        principalTable: "Product",
                        principalColumns: new[] { "Scope", "ApplicationId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "CatalogOperation",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RevisionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    State = table.Column<string>(type: "text", nullable: false),
                    Error = table.Column<string>(type: "text", nullable: true),
                    Created = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Due = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Claims = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CatalogOperation", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CatalogOperation_Revision_RevisionId",
                        column: x => x.RevisionId,
                        principalTable: "Revision",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Grant",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Scope = table.Column<string>(type: "text", nullable: false),
                    ApplicationId = table.Column<string>(type: "text", nullable: false),
                    Key = table.Column<string>(type: "text", nullable: false),
                    Locale = table.Column<string>(type: "text", nullable: false),
                    Variant = table.Column<string>(type: "text", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    Epoch = table.Column<int>(type: "integer", nullable: false),
                    Current = table.Column<Guid>(type: "uuid", nullable: true),
                    Scheduled = table.Column<Guid>(type: "uuid", nullable: true),
                    Effective = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ScheduleStatus = table.Column<string>(type: "text", nullable: true),
                    ScheduledBy = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Grant", x => x.Id);
                    table.UniqueConstraint("AK_Grant_Scope_ApplicationId_Id", x => new { x.Scope, x.ApplicationId, x.Id });
                    table.ForeignKey(
                        name: "FK_Grant_Product_Scope_ApplicationId",
                        columns: x => new { x.Scope, x.ApplicationId },
                        principalTable: "Product",
                        principalColumns: new[] { "Scope", "ApplicationId" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_Grant_Revision_Scope_Key_Locale_Variant_Current",
                        columns: x => new { x.Scope, x.Key, x.Locale, x.Variant, x.Current },
                        principalTable: "Revision",
                        principalColumns: new[] { "Scope", "Key", "Locale", "Variant", "Id" });
                    table.ForeignKey(
                        name: "FK_Grant_Revision_Scope_Key_Locale_Variant_Scheduled",
                        columns: x => new { x.Scope, x.Key, x.Locale, x.Variant, x.Scheduled },
                        principalTable: "Revision",
                        principalColumns: new[] { "Scope", "Key", "Locale", "Variant", "Id" });
                });

            migrationBuilder.CreateIndex(
                name: "IX_whatsapp_dispatch_Scope_ApplicationId_GrantId",
                table: "whatsapp_dispatch",
                columns: new[] { "Scope", "ApplicationId", "GrantId" });

            migrationBuilder.CreateIndex(
                name: "IX_whatsapp_dispatch_Scope_RevisionId",
                table: "whatsapp_dispatch",
                columns: new[] { "Scope", "RevisionId" });

            migrationBuilder.CreateIndex(
                name: "IX_AuditEntry_Scope_RevisionId_At",
                table: "AuditEntry",
                columns: new[] { "Scope", "RevisionId", "At" });

            migrationBuilder.CreateIndex(
                name: "IX_CatalogOperation_Due",
                table: "CatalogOperation",
                column: "Due");

            migrationBuilder.CreateIndex(
                name: "IX_CatalogOperation_RevisionId",
                table: "CatalogOperation",
                column: "RevisionId",
                unique: true,
                filter: "\"Kind\" = 'Create'");

            migrationBuilder.CreateIndex(
                name: "IX_Grant_Scope_ApplicationId_Key_Locale_Variant",
                table: "Grant",
                columns: new[] { "Scope", "ApplicationId", "Key", "Locale", "Variant" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Grant_Scope_Key_Locale_Variant_Current",
                table: "Grant",
                columns: new[] { "Scope", "Key", "Locale", "Variant", "Current" });

            migrationBuilder.CreateIndex(
                name: "IX_Grant_Scope_Key_Locale_Variant_Scheduled",
                table: "Grant",
                columns: new[] { "Scope", "Key", "Locale", "Variant", "Scheduled" });

            migrationBuilder.CreateIndex(
                name: "IX_MediaPreparation_DispatchId",
                table: "MediaPreparation",
                column: "DispatchId");

            migrationBuilder.CreateIndex(
                name: "IX_OperatorAccount_Scope_Login",
                table: "OperatorAccount",
                columns: new[] { "Scope", "Login" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OperatorSession_AccountId",
                table: "OperatorSession",
                column: "AccountId");

            migrationBuilder.CreateIndex(
                name: "IX_OperatorSession_Expires",
                table: "OperatorSession",
                column: "Expires");

            migrationBuilder.CreateIndex(
                name: "IX_Revision_Scope_Key_Locale_Variant_Number",
                table: "Revision",
                columns: new[] { "Scope", "Key", "Locale", "Variant", "Number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Revision_Scope_ProviderId_Locale",
                table: "Revision",
                columns: new[] { "Scope", "ProviderId", "Locale" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Revision_Scope_ProviderName_Locale",
                table: "Revision",
                columns: new[] { "Scope", "ProviderName", "Locale" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_whatsapp_dispatch_Grant_Scope_ApplicationId_GrantId",
                table: "whatsapp_dispatch",
                columns: new[] { "Scope", "ApplicationId", "GrantId" },
                principalTable: "Grant",
                principalColumns: new[] { "Scope", "ApplicationId", "Id" });

            migrationBuilder.AddForeignKey(
                name: "FK_whatsapp_dispatch_Revision_Scope_RevisionId",
                table: "whatsapp_dispatch",
                columns: new[] { "Scope", "RevisionId" },
                principalTable: "Revision",
                principalColumns: new[] { "Scope", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_whatsapp_dispatch_Grant_Scope_ApplicationId_GrantId",
                table: "whatsapp_dispatch");

            migrationBuilder.DropForeignKey(
                name: "FK_whatsapp_dispatch_Revision_Scope_RevisionId",
                table: "whatsapp_dispatch");

            migrationBuilder.DropTable(
                name: "AuditEntry");

            migrationBuilder.DropTable(
                name: "CatalogOperation");

            migrationBuilder.DropTable(
                name: "Grant");

            migrationBuilder.DropTable(
                name: "MediaPreparation");

            migrationBuilder.DropTable(
                name: "OperatorSession");

            migrationBuilder.DropTable(
                name: "RegisteredFile");

            migrationBuilder.DropTable(
                name: "Revision");

            migrationBuilder.DropTable(
                name: "OperatorAccount");

            migrationBuilder.DropTable(
                name: "Product");

            migrationBuilder.DropIndex(
                name: "IX_whatsapp_dispatch_Scope_ApplicationId_GrantId",
                table: "whatsapp_dispatch");

            migrationBuilder.DropIndex(
                name: "IX_whatsapp_dispatch_Scope_RevisionId",
                table: "whatsapp_dispatch");

            migrationBuilder.DropColumn(
                name: "Conflicts",
                table: "whatsapp_dispatch");

            migrationBuilder.DropColumn(
                name: "GrantEpoch",
                table: "whatsapp_dispatch");

            migrationBuilder.DropColumn(
                name: "GrantId",
                table: "whatsapp_dispatch");

            migrationBuilder.DropColumn(
                name: "ObjectVersion",
                table: "whatsapp_dispatch");

            migrationBuilder.DropColumn(
                name: "PrepareUntil",
                table: "whatsapp_dispatch");

            migrationBuilder.DropColumn(
                name: "Reason",
                table: "whatsapp_dispatch");

            migrationBuilder.DropColumn(
                name: "RequestDigest",
                table: "whatsapp_dispatch");

            migrationBuilder.DropColumn(
                name: "RevisionId",
                table: "whatsapp_dispatch");

            migrationBuilder.DropColumn(
                name: "Scope",
                table: "whatsapp_dispatch");

            migrationBuilder.DropColumn(
                name: "SimulatedHold",
                table: "whatsapp_dispatch");

            migrationBuilder.DropColumn(
                name: "Variant",
                table: "whatsapp_dispatch");
        }
    }
}
