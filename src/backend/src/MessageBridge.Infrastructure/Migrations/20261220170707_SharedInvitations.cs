using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MessageBridge.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261220170707_SharedInvitations : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // No recipient binding exists for older offers. Permanently retire them and their queued mail.
        migrationBuilder.Sql("""
            UPDATE "OperatorInvitation" SET "State"='Revoked', "Closed"=now(), "Version"="Version"+1, "Verifier"=NULL,
                   "Delivery"='Cancelled', "MailDue"=NULL, "ProtectedMail"=NULL WHERE "State"='Open';
            UPDATE "IdentityAttempt" SET "Expires"=now(), "ProtectedPayload"=NULL
              WHERE "InvitationId" IS NOT NULL AND "Expires">now();
            """);
        migrationBuilder.DropTable(
            name: "InvitationFailure");

        migrationBuilder.DropCheckConstraint(
            name: "CK_InvitationMail",
            table: "OperatorInvitation");

        migrationBuilder.DropCheckConstraint(
            name: "CK_InvitationState",
            table: "OperatorInvitation");

        migrationBuilder.DropColumn(
            name: "Verifier",
            table: "OperatorInvitation");

        migrationBuilder.AddColumn<Guid>(
            name: "ChallengeId",
            table: "OperatorInvitation",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "MaskedEmail",
            table: "OperatorInvitation",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "SyncDue",
            table: "OperatorInvitation",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_OperatorInvitation_Scope_SyncDue",
            table: "OperatorInvitation",
            columns: new[] { "Scope", "SyncDue" },
            filter: "\"SyncDue\" IS NOT NULL");

        migrationBuilder.AddCheckConstraint(
            name: "CK_InvitationMail",
            table: "OperatorInvitation",
            sql: "(\"Delivery\" IS NULL OR \"Delivery\" IN ('Queued', 'Submitted', 'Failed', 'Cancelled'))\nAND ((\"Delivery\" IS NOT DISTINCT FROM 'Queued' AND \"State\" = 'Open'\n      AND ((\"ProtectedMail\" IS NOT NULL AND \"MailDue\" IS NOT NULL AND \"ChallengeId\" IS NULL)\n       OR (\"ProtectedMail\" IS NULL AND \"MailDue\" IS NULL AND \"ChallengeId\" IS NOT NULL)))\n  OR (\"Delivery\" IS DISTINCT FROM 'Queued' AND \"ProtectedMail\" IS NULL AND \"MailDue\" IS NULL))");

        migrationBuilder.AddCheckConstraint(
            name: "CK_InvitationState",
            table: "OperatorInvitation",
            sql: "\"Role\" = 'TemplateManager' AND \"Version\" > 0 AND \"Expires\" > \"Created\" AND\n((\"State\" = 'Open' AND \"Closed\" IS NULL)\nOR (\"State\" IN ('Accepted','Replaced','Revoked','Expired') AND \"Closed\" IS NOT NULL))\nAND (\"State\" = 'Accepted') = (\"AccountId\" IS NOT NULL)\nAND (\"State\" = 'Replaced') = (\"ReplacementId\" IS NOT NULL)");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        throw new NotSupportedException("Invitation recipient binding cannot be downgraded.");
    }
}
