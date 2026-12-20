using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261220013533_FederatedOperatorAccess : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "AuthTime",
            table: "OperatorSession",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string[]>(
            name: "AuthenticationMethods",
            table: "OperatorSession",
            type: "text[]",
            nullable: false,
            defaultValueSql: "ARRAY[]::text[]");

        migrationBuilder.AddColumn<string>(
            name: "ClientId",
            table: "OperatorSession",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "ContactVersion",
            table: "OperatorSession",
            type: "bigint",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "IdentityLinkId",
            table: "OperatorSession",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Issuer",
            table: "OperatorSession",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "LinkGeneration",
            table: "OperatorSession",
            type: "bigint",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Product",
            table: "OperatorSession",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "ProviderExpires",
            table: "OperatorSession",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ProviderSid",
            table: "OperatorSession",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ProviderSubject",
            table: "OperatorSession",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "RevocationReason",
            table: "OperatorSession",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "RevokedAt",
            table: "OperatorSession",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "SecurityRevision",
            table: "OperatorSession",
            type: "bigint",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "StatusVerifiedAt",
            table: "OperatorSession",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "PasswordHash",
            table: "OperatorAccount",
            type: "text",
            nullable: true,
            oldClrType: typeof(string),
            oldType: "text");

        migrationBuilder.AddColumn<long>(
            name: "Generation",
            table: "OperatorAccount",
            type: "bigint",
            nullable: false,
            defaultValue: 1L);

        migrationBuilder.AddColumn<Guid>(
            name: "OperatorId",
            table: "AuditEntry",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "TraceReference",
            table: "AuditEntry",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddUniqueConstraint(
            name: "AK_OperatorAccount_Scope_Id",
            table: "OperatorAccount",
            columns: new[] { "Scope", "Id" });

        migrationBuilder.CreateTable(
            name: "IdentityAttempt",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Scope = table.Column<string>(type: "text", nullable: false),
                HandleHash = table.Column<string>(type: "text", nullable: false),
                ProtectedPayload = table.Column<string>(type: "text", nullable: true),
                Purpose = table.Column<string>(type: "text", nullable: false),
                Created = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Expires = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Claimed = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Completed = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                SessionId = table.Column<Guid>(type: "uuid", nullable: true),
                SessionGeneration = table.Column<long>(type: "bigint", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_IdentityAttempt", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "IdentityEnrollment",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Scope = table.Column<string>(type: "text", nullable: false),
                Issuer = table.Column<string>(type: "text", nullable: false),
                Product = table.Column<string>(type: "text", nullable: false),
                Subject = table.Column<string>(type: "text", nullable: false),
                Created = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Expires = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                State = table.Column<string>(type: "text", nullable: false),
                Decided = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                AccountId = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_IdentityEnrollment", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "IdentityEventInbox",
            columns: table => new
            {
                Scope = table.Column<string>(type: "text", nullable: false),
                Issuer = table.Column<string>(type: "text", nullable: false),
                Product = table.Column<string>(type: "text", nullable: false),
                EventId = table.Column<Guid>(type: "uuid", nullable: false),
                Position = table.Column<long>(type: "bigint", nullable: false),
                Digest = table.Column<string>(type: "text", nullable: false),
                Received = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Applied = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_IdentityEventInbox", x => new { x.Scope, x.Issuer, x.Product, x.EventId });
            });

        migrationBuilder.CreateTable(
            name: "IdentityLogoutInbox",
            columns: table => new
            {
                Scope = table.Column<string>(type: "text", nullable: false),
                Issuer = table.Column<string>(type: "text", nullable: false),
                ClientId = table.Column<string>(type: "text", nullable: false),
                Jti = table.Column<string>(type: "text", nullable: false),
                Digest = table.Column<string>(type: "text", nullable: false),
                Received = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_IdentityLogoutInbox", x => new { x.Scope, x.Issuer, x.ClientId, x.Jti });
            });

        migrationBuilder.CreateTable(
            name: "IdentityProductSubject",
            columns: table => new
            {
                Scope = table.Column<string>(type: "text", nullable: false),
                Issuer = table.Column<string>(type: "text", nullable: false),
                Product = table.Column<string>(type: "text", nullable: false),
                Subject = table.Column<string>(type: "text", nullable: false),
                RevisionFloor = table.Column<long>(type: "bigint", nullable: false),
                ContactVersion = table.Column<long>(type: "bigint", nullable: false),
                State = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_IdentityProductSubject", x => new { x.Scope, x.Issuer, x.Product, x.Subject });
            });

        migrationBuilder.CreateTable(
            name: "IdentityProof",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Scope = table.Column<string>(type: "text", nullable: false),
                HandleHash = table.Column<string>(type: "text", nullable: false),
                SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                LinkGeneration = table.Column<long>(type: "bigint", nullable: false),
                SecurityRevision = table.Column<long>(type: "bigint", nullable: false),
                Operation = table.Column<string>(type: "text", nullable: false),
                InputDigest = table.Column<string>(type: "text", nullable: false),
                ResourceVersion = table.Column<string>(type: "text", nullable: false),
                RequestId = table.Column<string>(type: "text", nullable: false),
                Expires = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Consumed = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_IdentityProof", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "IdentitySessionTombstone",
            columns: table => new
            {
                Scope = table.Column<string>(type: "text", nullable: false),
                Issuer = table.Column<string>(type: "text", nullable: false),
                Product = table.Column<string>(type: "text", nullable: false),
                Sid = table.Column<string>(type: "text", nullable: false),
                Revoked = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                RetainUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_IdentitySessionTombstone", x => new { x.Scope, x.Issuer, x.Product, x.Sid });
            });

        migrationBuilder.CreateTable(
            name: "IdentitySignalWork",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Scope = table.Column<string>(type: "text", nullable: false),
                Issuer = table.Column<string>(type: "text", nullable: false),
                Product = table.Column<string>(type: "text", nullable: false),
                Subject = table.Column<string>(type: "text", nullable: false),
                LinkId = table.Column<Guid>(type: "uuid", nullable: false),
                Generation = table.Column<long>(type: "bigint", nullable: false),
                Type = table.Column<string>(type: "text", nullable: false),
                State = table.Column<string>(type: "text", nullable: false),
                Created = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Due = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Attempts = table.Column<int>(type: "integer", nullable: false),
                Lease = table.Column<Guid>(type: "uuid", nullable: true),
                LeaseUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Committed = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_IdentitySignalWork", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "IdentityStream",
            columns: table => new
            {
                Scope = table.Column<string>(type: "text", nullable: false),
                Issuer = table.Column<string>(type: "text", nullable: false),
                Product = table.Column<string>(type: "text", nullable: false),
                Position = table.Column<long>(type: "bigint", nullable: false),
                Uncertain = table.Column<bool>(type: "boolean", nullable: false),
                GapSince = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastReconciled = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Lease = table.Column<Guid>(type: "uuid", nullable: true),
                LeaseUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_IdentityStream", x => new { x.Scope, x.Issuer, x.Product });
            });

        migrationBuilder.CreateTable(
            name: "IdentityTerminationWork",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Scope = table.Column<string>(type: "text", nullable: false),
                Issuer = table.Column<string>(type: "text", nullable: false),
                Product = table.Column<string>(type: "text", nullable: false),
                Subject = table.Column<string>(type: "text", nullable: false),
                Sid = table.Column<string>(type: "text", nullable: false),
                State = table.Column<string>(type: "text", nullable: false),
                Created = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Due = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Attempts = table.Column<int>(type: "integer", nullable: false),
                Lease = table.Column<Guid>(type: "uuid", nullable: true),
                LeaseUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Committed = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_IdentityTerminationWork", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "OperatorIdentityLink",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Scope = table.Column<string>(type: "text", nullable: false),
                Issuer = table.Column<string>(type: "text", nullable: false),
                Product = table.Column<string>(type: "text", nullable: false),
                Subject = table.Column<string>(type: "text", nullable: false),
                AccountId = table.Column<Guid>(type: "uuid", nullable: false),
                Generation = table.Column<long>(type: "bigint", nullable: false),
                State = table.Column<string>(type: "text", nullable: false),
                LinkedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ProtectedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_OperatorIdentityLink", x => x.Id);
                table.ForeignKey(
                    name: "FK_OperatorIdentityLink_OperatorAccount_Scope_AccountId",
                    columns: x => new { x.Scope, x.AccountId },
                    principalTable: "OperatorAccount",
                    principalColumns: new[] { "Scope", "Id" },
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_OperatorSession_IdentityLinkId",
            table: "OperatorSession",
            column: "IdentityLinkId");

        migrationBuilder.CreateIndex(
            name: "IX_OperatorSession_Issuer_Product_ProviderSid",
            table: "OperatorSession",
            columns: new[] { "Issuer", "Product", "ProviderSid" },
            filter: "\"Revoked\" = false");

        migrationBuilder.CreateIndex(
            name: "IX_OperatorSession_Issuer_Product_ProviderSubject",
            table: "OperatorSession",
            columns: new[] { "Issuer", "Product", "ProviderSubject" },
            filter: "\"Revoked\" = false");

        migrationBuilder.CreateIndex(
            name: "IX_IdentityAttempt_Expires",
            table: "IdentityAttempt",
            column: "Expires");

        migrationBuilder.CreateIndex(
            name: "IX_IdentityAttempt_Scope_HandleHash",
            table: "IdentityAttempt",
            columns: new[] { "Scope", "HandleHash" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_IdentityEnrollment_Scope_Issuer_Product_Subject",
            table: "IdentityEnrollment",
            columns: new[] { "Scope", "Issuer", "Product", "Subject" },
            unique: true,
            filter: "\"State\" = 'pending'");

        migrationBuilder.CreateIndex(
            name: "IX_IdentityEnrollment_Scope_State_Expires",
            table: "IdentityEnrollment",
            columns: new[] { "Scope", "State", "Expires" });

        migrationBuilder.CreateIndex(
            name: "IX_IdentityEventInbox_Scope_Issuer_Product_Position",
            table: "IdentityEventInbox",
            columns: new[] { "Scope", "Issuer", "Product", "Position" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_IdentityProof_Expires",
            table: "IdentityProof",
            column: "Expires");

        migrationBuilder.CreateIndex(
            name: "IX_IdentityProof_Scope_HandleHash",
            table: "IdentityProof",
            columns: new[] { "Scope", "HandleHash" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_IdentitySessionTombstone_RetainUntil",
            table: "IdentitySessionTombstone",
            column: "RetainUntil");

        migrationBuilder.CreateIndex(
            name: "IX_IdentitySignalWork_LinkId_Generation_Type",
            table: "IdentitySignalWork",
            columns: new[] { "LinkId", "Generation", "Type" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_IdentitySignalWork_Scope_State_Due",
            table: "IdentitySignalWork",
            columns: new[] { "Scope", "State", "Due" });

        migrationBuilder.CreateIndex(
            name: "IX_IdentityTerminationWork_Scope_Issuer_Product_Subject_Sid",
            table: "IdentityTerminationWork",
            columns: new[] { "Scope", "Issuer", "Product", "Subject", "Sid" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_IdentityTerminationWork_Scope_State_Due",
            table: "IdentityTerminationWork",
            columns: new[] { "Scope", "State", "Due" });

        migrationBuilder.CreateIndex(
            name: "IX_OperatorIdentityLink_Scope_AccountId",
            table: "OperatorIdentityLink",
            columns: new[] { "Scope", "AccountId" },
            unique: true,
            filter: "\"State\" NOT IN ('disabled', 'disconnected')");

        migrationBuilder.CreateIndex(
            name: "IX_OperatorIdentityLink_Scope_Issuer_Subject",
            table: "OperatorIdentityLink",
            columns: new[] { "Scope", "Issuer", "Subject" },
            unique: true);

        migrationBuilder.AddForeignKey(
            name: "FK_OperatorSession_OperatorIdentityLink_IdentityLinkId",
            table: "OperatorSession",
            column: "IdentityLinkId",
            principalTable: "OperatorIdentityLink",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_OperatorSession_OperatorIdentityLink_IdentityLinkId",
            table: "OperatorSession");

        migrationBuilder.DropTable(
            name: "IdentityAttempt");

        migrationBuilder.DropTable(
            name: "IdentityEnrollment");

        migrationBuilder.DropTable(
            name: "IdentityEventInbox");

        migrationBuilder.DropTable(
            name: "IdentityLogoutInbox");

        migrationBuilder.DropTable(
            name: "IdentityProductSubject");

        migrationBuilder.DropTable(
            name: "IdentityProof");

        migrationBuilder.DropTable(
            name: "IdentitySessionTombstone");

        migrationBuilder.DropTable(
            name: "IdentitySignalWork");

        migrationBuilder.DropTable(
            name: "IdentityStream");

        migrationBuilder.DropTable(
            name: "IdentityTerminationWork");

        migrationBuilder.DropTable(
            name: "OperatorIdentityLink");

        migrationBuilder.DropIndex(
            name: "IX_OperatorSession_IdentityLinkId",
            table: "OperatorSession");

        migrationBuilder.DropIndex(
            name: "IX_OperatorSession_Issuer_Product_ProviderSid",
            table: "OperatorSession");

        migrationBuilder.DropIndex(
            name: "IX_OperatorSession_Issuer_Product_ProviderSubject",
            table: "OperatorSession");

        migrationBuilder.DropUniqueConstraint(
            name: "AK_OperatorAccount_Scope_Id",
            table: "OperatorAccount");

        migrationBuilder.DropColumn(
            name: "AuthTime",
            table: "OperatorSession");

        migrationBuilder.DropColumn(
            name: "AuthenticationMethods",
            table: "OperatorSession");

        migrationBuilder.DropColumn(
            name: "ClientId",
            table: "OperatorSession");

        migrationBuilder.DropColumn(
            name: "ContactVersion",
            table: "OperatorSession");

        migrationBuilder.DropColumn(
            name: "IdentityLinkId",
            table: "OperatorSession");

        migrationBuilder.DropColumn(
            name: "Issuer",
            table: "OperatorSession");

        migrationBuilder.DropColumn(
            name: "LinkGeneration",
            table: "OperatorSession");

        migrationBuilder.DropColumn(
            name: "Product",
            table: "OperatorSession");

        migrationBuilder.DropColumn(
            name: "ProviderExpires",
            table: "OperatorSession");

        migrationBuilder.DropColumn(
            name: "ProviderSid",
            table: "OperatorSession");

        migrationBuilder.DropColumn(
            name: "ProviderSubject",
            table: "OperatorSession");

        migrationBuilder.DropColumn(
            name: "RevocationReason",
            table: "OperatorSession");

        migrationBuilder.DropColumn(
            name: "RevokedAt",
            table: "OperatorSession");

        migrationBuilder.DropColumn(
            name: "SecurityRevision",
            table: "OperatorSession");

        migrationBuilder.DropColumn(
            name: "StatusVerifiedAt",
            table: "OperatorSession");

        migrationBuilder.DropColumn(
            name: "Generation",
            table: "OperatorAccount");

        migrationBuilder.DropColumn(
            name: "OperatorId",
            table: "AuditEntry");

        migrationBuilder.DropColumn(
            name: "TraceReference",
            table: "AuditEntry");

        migrationBuilder.AlterColumn<string>(
            name: "PasswordHash",
            table: "OperatorAccount",
            type: "text",
            nullable: false,
            defaultValue: "",
            oldClrType: typeof(string),
            oldType: "text",
            oldNullable: true);
    }
}
