using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261220152701_OperatorAccess : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(
            name: "AccessVersion",
            table: "OperatorSession",
            type: "bigint",
            nullable: false,
            defaultValue: 0L);

        migrationBuilder.AddColumn<long>(
            name: "AccessVersion",
            table: "OperatorAccount",
            type: "bigint",
            nullable: false,
            defaultValue: 1L);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "Changed",
            table: "OperatorAccount",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "Created",
            table: "OperatorAccount",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Creator",
            table: "OperatorAccount",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "EligibleAfter",
            table: "OperatorAccount",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Role",
            table: "OperatorAccount",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "InvitationId",
            table: "IdentityAttempt",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "InvitationVersion",
            table: "IdentityAttempt",
            type: "bigint",
            nullable: true);

        // Retire every equal-access browser credential while dashboard ingress is drained.
        migrationBuilder.Sql("""
            UPDATE "OperatorSession" SET "Revoked" = true, "RevokedAt" = now(), "RevocationReason" = 'role_cutover'
              WHERE NOT "Revoked";
            UPDATE "IdentityProof" SET "Consumed" = now() WHERE "Consumed" IS NULL;
            UPDATE "IdentityAttempt" SET "ProtectedPayload" = NULL, "Expires" = now() WHERE "Expires" > now();
            """);

        migrationBuilder.CreateTable(
            name: "AccessEvent",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Scope = table.Column<string>(type: "text", nullable: false),
                ActorId = table.Column<Guid>(type: "uuid", nullable: true),
                Actor = table.Column<string>(type: "text", nullable: false),
                TargetId = table.Column<Guid>(type: "uuid", nullable: true),
                InvitationId = table.Column<Guid>(type: "uuid", nullable: true),
                OperationId = table.Column<Guid>(type: "uuid", nullable: true),
                InputHash = table.Column<string>(type: "text", nullable: true),
                Role = table.Column<string>(type: "text", nullable: true),
                Previous = table.Column<string>(type: "text", nullable: true),
                State = table.Column<string>(type: "text", nullable: false),
                Reason = table.Column<string>(type: "text", nullable: true),
                At = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AccessEvent", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "InvitationFailure",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Scope = table.Column<string>(type: "text", nullable: false),
                InvitationId = table.Column<Guid>(type: "uuid", nullable: true),
                SourceHash = table.Column<string>(type: "text", nullable: false),
                At = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_InvitationFailure", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "OperatorInvitation",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Scope = table.Column<string>(type: "text", nullable: false),
                Issuer = table.Column<string>(type: "text", nullable: false),
                Product = table.Column<string>(type: "text", nullable: false),
                ClientId = table.Column<string>(type: "text", nullable: false),
                Alias = table.Column<string>(type: "text", nullable: false),
                Role = table.Column<string>(type: "text", nullable: false),
                CreatorId = table.Column<Guid>(type: "uuid", nullable: false),
                CreatorVersion = table.Column<long>(type: "bigint", nullable: false),
                Created = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Expires = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Verifier = table.Column<byte[]>(type: "bytea", nullable: true),
                State = table.Column<string>(type: "text", nullable: false),
                Version = table.Column<long>(type: "bigint", nullable: false),
                Closed = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                AccountId = table.Column<Guid>(type: "uuid", nullable: true),
                ReplacementId = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_OperatorInvitation", x => x.Id);
                table.UniqueConstraint("AK_OperatorInvitation_Scope_Id", x => new { x.Scope, x.Id });
                table.CheckConstraint("CK_InvitationState", "\"Role\" = 'TemplateManager' AND \"Version\" > 0 AND \"Expires\" > \"Created\" AND\n((\"State\" = 'Open' AND \"Verifier\" IS NOT NULL AND \"Closed\" IS NULL)\nOR (\"State\" IN ('Accepted','Replaced','Revoked','Expired') AND \"Verifier\" IS NULL AND \"Closed\" IS NOT NULL))\nAND (\"State\" = 'Accepted') = (\"AccountId\" IS NOT NULL)\nAND (\"State\" = 'Replaced') = (\"ReplacementId\" IS NOT NULL)");
                table.ForeignKey(
                    name: "FK_OperatorInvitation_OperatorAccount_Scope_AccountId",
                    columns: x => new { x.Scope, x.AccountId },
                    principalTable: "OperatorAccount",
                    principalColumns: new[] { "Scope", "Id" },
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_OperatorInvitation_OperatorAccount_Scope_CreatorId",
                    columns: x => new { x.Scope, x.CreatorId },
                    principalTable: "OperatorAccount",
                    principalColumns: new[] { "Scope", "Id" },
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.AddCheckConstraint(
            name: "CK_OperatorAccess",
            table: "OperatorAccount",
            sql: "\"AccessVersion\" > 0 AND (\"Role\" IS NULL OR \"Role\" IN ('Admin','TemplateManager'))");

        migrationBuilder.CreateIndex(
            name: "IX_IdentityAttempt_Scope_InvitationId",
            table: "IdentityAttempt",
            columns: new[] { "Scope", "InvitationId" });

        migrationBuilder.AddCheckConstraint(
            name: "CK_InvitationIntent",
            table: "IdentityAttempt",
            sql: "(\"InvitationId\" IS NULL) = (\"InvitationVersion\" IS NULL)");

        migrationBuilder.CreateIndex(
            name: "IX_AccessEvent_Scope_At",
            table: "AccessEvent",
            columns: new[] { "Scope", "At" });

        migrationBuilder.CreateIndex(
            name: "IX_AccessEvent_Scope_OperationId",
            table: "AccessEvent",
            columns: new[] { "Scope", "OperationId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_InvitationFailure_Scope_InvitationId_At",
            table: "InvitationFailure",
            columns: new[] { "Scope", "InvitationId", "At" });

        migrationBuilder.CreateIndex(
            name: "IX_InvitationFailure_Scope_SourceHash_At",
            table: "InvitationFailure",
            columns: new[] { "Scope", "SourceHash", "At" });

        migrationBuilder.CreateIndex(
            name: "IX_OperatorInvitation_Scope_AccountId",
            table: "OperatorInvitation",
            columns: new[] { "Scope", "AccountId" });

        migrationBuilder.CreateIndex(
            name: "IX_OperatorInvitation_Scope_Alias",
            table: "OperatorInvitation",
            columns: new[] { "Scope", "Alias" },
            unique: true,
            filter: "\"State\" = 'Open'");

        migrationBuilder.CreateIndex(
            name: "IX_OperatorInvitation_Scope_CreatorId",
            table: "OperatorInvitation",
            columns: new[] { "Scope", "CreatorId" });

        migrationBuilder.CreateIndex(
            name: "IX_OperatorInvitation_Scope_State_Expires",
            table: "OperatorInvitation",
            columns: new[] { "Scope", "State", "Expires" });

        migrationBuilder.AddForeignKey(
            name: "FK_IdentityAttempt_OperatorInvitation_Scope_InvitationId",
            table: "IdentityAttempt",
            columns: new[] { "Scope", "InvitationId" },
            principalTable: "OperatorInvitation",
            principalColumns: new[] { "Scope", "Id" },
            onDelete: ReferentialAction.Restrict);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        throw new NotSupportedException("Role-aware rollback requires retaining access controls and revocations.");
    }
}
