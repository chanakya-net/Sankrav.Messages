using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MessageBridge.Infrastructure.Identity;

public interface IIdentityBaselineVerifier
{
    Task<bool> ExistsAsync(long position, CancellationToken ct);
}

public sealed partial class IdentityProvisioning(
    MessageBridgeDbContext db, CatalogSettings settings, TimeProvider clock, IConfiguration? config = null,
    IIdentityBaselineVerifier? verifier = null, IIdentityAssignment? assignment = null)
{
    private string Scope => settings.Scope;

    public async Task RunAsync(string[] args, TextWriter output, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        var now = clock.GetUtcNow();
        switch (args)
        {
            case ["identity-approve-test" or "identity-cancel-test", var reference, var scope, var actor, var reason]:
                RequireScope(scope);
                await DecideTestAsync(Guid.Parse(reference), args[0] == "identity-approve-test",
                    new ProvisioningDecision(actor, reason, now), ct);
                break;
            case ["identity-pending"]:
                await PendingAsync(output, now, ct);
                break;
            case ["identity-work"]:
                await WorkAsync(output, ct);
                break;
            case ["identity-approve", var reference, var alias, var scope, var actor, var reason]:
                RequireScope(scope);
                await ApproveAsync(Guid.Parse(reference), alias, new ProvisioningDecision(actor, reason, now), ct);
                break;
            case ["identity-deny", var reference, var scope, var actor, var reason]:
                RequireScope(scope);
                await DenyAsync(Guid.Parse(reference), new ProvisioningDecision(actor, reason, now), ct);
                break;
            case ["identity-reconcile", var scope, var baseline, var actor, var reason]:
                RequireScope(scope);
                await ReconcileAsync(long.Parse(baseline, System.Globalization.CultureInfo.InvariantCulture),
                    new ProvisioningDecision(actor, reason, now), ct);
                break;
            case ["identity-enable", var alias, var scope, var actor, var reason]:
                RequireScope(scope);
                await EnableAsync(alias, new ProvisioningDecision(actor, reason, now), ct);
                break;
            case ["identity-disable", var alias, var scope, var actor, var reason]:
                RequireScope(scope);
                await DisableAsync(alias, new ProvisioningDecision(actor, reason, now), ct);
                break;
            default:
                throw new ArgumentException("Invalid deployment operator command.");
        }
    }

    private void RequireScope(string expected)
    {
        if (expected != Scope)
        {
            throw new InvalidOperationException("The configured operator scope does not match the expected deployment.");
        }
    }

    private async Task PendingAsync(TextWriter output, DateTimeOffset now, CancellationToken ct)
    {
        var pending = await db.Set<IdentityEnrollment>().AsNoTracking()
            .Where(r => r.Scope == Scope && r.State == "pending" && r.Expires > now)
            .OrderBy(r => r.Created).ThenBy(r => r.Id)
            .Select(r => new { r.Id, r.Created, r.Expires }).ToListAsync(ct);
        foreach (var request in pending)
        {
            await output.WriteLineAsync(FormattableString.Invariant($"{request.Id:D} {request.Created:O} {request.Expires:O}"));
        }
    }

    private async Task WorkAsync(TextWriter output, CancellationToken ct)
    {
        var parked = await db.Set<IdentitySignalWork>().CountAsync(w => w.Scope == Scope && w.State == "parked", ct);
        var signals = await db.Set<IdentitySignalWork>().CountAsync(w => w.Scope == Scope && w.State == "pending", ct);
        var terms = await db.Set<IdentityTerminationWork>().CountAsync(w => w.Scope == Scope && w.State == "pending", ct);
        var gaps = await db.Set<IdentityStream>().CountAsync(s => s.Scope == Scope && s.Uncertain, ct);
        var quarantined = await db.Set<IdentityStream>().CountAsync(s => s.Scope == Scope && s.Quarantined, ct);
        var replay = await db.Set<IdentitySnapshotPosition>().CountAsync(p => p.Scope == Scope, ct);
        var review = await db.Set<IdentityDeletionReview>().CountAsync(r => r.Scope == Scope && r.State == "pending", ct);
        var pendingReceipts = await db.Set<IdentityEventInbox>()
            .CountAsync(e => e.Scope == Scope && e.ApplicationState == "pending", ct);
        var failedReceipts = await db.Set<IdentityEventInbox>()
            .CountAsync(e => e.Scope == Scope && e.ApplicationState == "quarantined", ct);
        var oldest = await db.Set<IdentitySignalWork>().Where(w => w.Scope == Scope && w.State == "pending")
            .Select(w => (DateTimeOffset?)w.Created).MinAsync(ct);
        var gapSince = await db.Set<IdentityStream>().Where(s => s.Scope == Scope && s.Uncertain)
            .Select(s => s.GapSince).MinAsync(ct);
        await output.WriteLineAsync(FormattableString.Invariant(
            $"Signals pending: {signals}; terminations pending: {terms}; gaps: {gaps}; quarantined streams: {quarantined}"));
        await output.WriteLineAsync(FormattableString.Invariant($"Signals parked: {parked}"));
        await output.WriteLineAsync(FormattableString.Invariant(
            $"Positions known only from snapshots: {replay}; deletion reviews pending: {review}"));
        await output.WriteLineAsync(FormattableString.Invariant($"Oldest pending signal: {oldest:O}; oldest gap: {gapSince:O}"));
        if (config?.GetValue<bool>("OperatorIdentity:ReportApplication") != true)
        {
            await output.WriteLineAsync("Application reporting disabled.");
        }
        await output.WriteLineAsync(FormattableString.Invariant(
            $"Application receipts pending: {pendingReceipts}; quarantined: {failedReceipts}"));
    }

    private async Task ApproveAsync(Guid reference, string alias, ProvisioningDecision decision, CancellationToken ct)
    {
        ValidateDecision(decision, alias);
        await using var tx = await IdentityLock.BeginAsync(db, Scope, ct);
        db.ChangeTracker.Clear();
        var request = await PendingRequestAsync(reference, clock.GetUtcNow(), ct);
        await CheckAliasAsync(alias, ct);
        var previous = await db.Set<OperatorIdentityLink>().SingleOrDefaultAsync(l => l.Scope == Scope
            && l.Issuer == request.Issuer && l.Subject == request.Subject, ct);
        var account = await db.Set<OperatorAccount>().SingleOrDefaultAsync(a => a.Scope == Scope && a.Login == alias, ct);
        if (account?.Role == "TemplateManager" || previous != null && (account == null || previous.AccountId != account.Id
            || previous.State != "disabled"
            || !account.Enabled || account.Generation <= previous.Generation || previous.Product != request.Product))
        {
            throw new InvalidOperationException("The identity already has a different or ineligible scoped mapping.");
        }
        if (account == null)
        {
            account = new OperatorAccount { Scope = Scope, Login = alias };
            db.Add(account);
        }
        else if (!account.Enabled || await db.Set<OperatorIdentityLink>().AnyAsync(l => l.Scope == Scope
                     && l.AccountId == account.Id && l.State != "disabled" && l.State != "disconnected", ct))
        {
            throw new InvalidOperationException("The named operator is disabled or already mapped.");
        }
        else
        {
            account.Generation++;
            await RevokeAccountSessionsAsync(account.Id, decision.Now, ct);
        }
        if (previous != null)
        {
            previous.Generation = account.Generation;
            previous.State = "approved";
            previous.LinkedAt = null;
            previous.ProtectedAt = null;
        }
        else
        {
            db.Add(new OperatorIdentityLink
            {
                Scope = Scope,
                Issuer = request.Issuer,
                Product = request.Product,
                Subject = request.Subject,
                AccountId = account.Id,
                Generation = account.Generation
            });
        }
        account.Role = "Admin";
        account.AccessVersion++;
        account.Created ??= decision.Now;
        account.Changed = decision.Now;
        account.Creator ??= decision.Actor;
        request.State = "approved";
        request.Decided = decision.Now;
        request.AccountId = account.Id;
        Audit(decision, "Identity approval", reference, account.Id);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task CheckAliasAsync(string alias, CancellationToken ct)
    {
        var invite = await db.Set<OperatorInvitation>().SingleOrDefaultAsync(i => i.Scope == Scope
            && i.Alias == alias && i.State == "Open", ct);
        if (invite != null)
        {
            var now = clock.GetUtcNow();
            if (invite.Expires > now)
            {
                throw new InvalidOperationException("The alias is reserved by an invitation.");
            }
            InvitationService.Close(db, invite, "Expired", now);
        }
    }

    private async Task DenyAsync(Guid reference, ProvisioningDecision decision, CancellationToken ct)
    {
        ValidateDecision(decision);
        await using var tx = await IdentityLock.BeginAsync(db, Scope, ct);
        db.ChangeTracker.Clear();
        var request = await PendingRequestAsync(reference, decision.Now, ct);
        request.State = "denied";
        request.Decided = decision.Now;
        Audit(decision, "Identity enrollment denied", reference);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task ReconcileAsync(long baseline, ProvisioningDecision decision, CancellationToken ct)
    {
        ValidateDecision(decision);
        var issuer = config?["OperatorIdentity:Issuer"];
        var product = config?["OperatorIdentity:Product"];
        if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(product) || baseline < 0)
        {
            throw new ArgumentException("An explicit deployment and nonnegative verified position are required.");
        }
        var current = await db.Set<IdentityStream>().AsNoTracking().Where(s => s.Scope == Scope
                && s.Issuer == issuer && s.Product == product)
            .Select(s => (long?)s.Position).SingleOrDefaultAsync(ct);
        if (current == null || (baseline > current && (verifier == null || !await verifier.ExistsAsync(baseline, ct))))
        {
            throw new InvalidOperationException("The provider has not confirmed this stream position.");
        }
        await using var tx = await IdentityLock.BeginAsync(db, Scope, ct);
        db.ChangeTracker.Clear();
        var stream = await db.Set<IdentityStream>().SingleOrDefaultAsync(s => s.Scope == Scope && s.Issuer == issuer
            && s.Product == product, ct) ?? throw new InvalidOperationException("Unknown identity stream.");
        if (!stream.Uncertain || baseline < stream.Position)
        {
            throw new InvalidOperationException("Reconciliation requires an uncertain stream and a non-regressing position.");
        }
        foreach (var session in await db.Set<OperatorSession>().Where(s => s.Account.Scope == Scope
                     && s.Issuer == issuer && s.Product == product && !s.Revoked).ToListAsync(ct))
        {
            session.Revoked = true;
            session.RevokedAt = decision.Now;
            session.RevocationReason = "operator_reconcile";
        }
        foreach (var attempt in await db.Set<IdentityAttempt>()
                     .Where(a => a.Scope == Scope && a.Expires > decision.Now).ToListAsync(ct))
        {
            attempt.ProtectedPayload = null;
            attempt.Expires = decision.Now;
        }
        stream.Position = baseline;
        stream.AcknowledgedBaseline = Math.Max(stream.AcknowledgedBaseline, baseline);
        stream.Quarantined = false;
        stream.Uncertain = true;
        stream.GapSince = decision.Now;
        stream.GapReason = "operator_reconcile";
        stream.LastSnapshotAt = null;
        stream.Lease = null;
        stream.LeaseUntil = null;
        await ClearWorkLeasesAsync(issuer, product, ct);
        Audit(decision, FormattableString.Invariant($"Identity reconciliation baseline {baseline}"), Guid.NewGuid());
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task ClearWorkLeasesAsync(string issuer, string product, CancellationToken ct)
    {
        foreach (var work in await db.Set<IdentitySignalWork>().Where(w => w.Scope == Scope && w.Issuer == issuer
                     && w.Product == product && w.Lease != null).ToListAsync(ct))
        {
            work.Lease = null;
            work.LeaseUntil = null;
        }
        foreach (var work in await db.Set<IdentityTerminationWork>().Where(w => w.Scope == Scope && w.Issuer == issuer
                     && w.Product == product && w.Lease != null).ToListAsync(ct))
        {
            work.Lease = null;
            work.LeaseUntil = null;
        }
        foreach (var work in await db.Set<IdentityEventInbox>().Where(w => w.Scope == Scope && w.Issuer == issuer
                     && w.Product == product && w.ApplicationLease != null).ToListAsync(ct))
        {
            work.ApplicationLease = null;
            work.ApplicationLeaseUntil = null;
        }
    }

    private async Task EnableAsync(string alias, ProvisioningDecision decision, CancellationToken ct)
    {
        ValidateDecision(decision, alias);
        await using var tx = await IdentityLock.BeginAsync(db, Scope, ct);
        db.ChangeTracker.Clear();
        var account = await db.Set<OperatorAccount>().SingleOrDefaultAsync(a => a.Scope == Scope
            && a.Login == alias && a.Role != "TemplateManager", ct)
            ?? throw new InvalidOperationException("Unknown operator.");
        if (account.Enabled || await db.Set<OperatorIdentityLink>().AnyAsync(l => l.Scope == Scope && l.AccountId == account.Id
            && l.State != "disabled" && l.State != "disconnected", ct))
        {
            throw new InvalidOperationException("The operator is already enabled or still mapped.");
        }
        account.Generation++;
        account.AccessVersion++;
        account.Changed = decision.Now;
        account.Enabled = true;
        Audit(decision, "Identity operator enabled for new approval", account.Id, account.Id);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task DisableAsync(string alias, ProvisioningDecision decision, CancellationToken ct)
    {
        ValidateDecision(decision, alias);
        await using var tx = await IdentityLock.BeginAsync(db, Scope, ct);
        db.ChangeTracker.Clear();
        var account = await db.Set<OperatorAccount>().SingleOrDefaultAsync(a => a.Scope == Scope
            && a.Login == alias && a.Role != "TemplateManager", ct)
            ?? throw new InvalidOperationException("Unknown operator.");
        if (account.Enabled)
        {
            account.Enabled = false;
            account.AccessVersion++;
            account.Changed = decision.Now;
            await InvitationService.CancelIssuedAsync(db, account.Id, Scope, decision.Now, ct);
            account.Generation++;
            foreach (var link in await db.Set<OperatorIdentityLink>()
                         .Where(l => l.Scope == Scope && l.AccountId == account.Id).ToListAsync(ct))
            {
                link.State = "disabled";
                link.Generation = account.Generation;
            }
            await RevokeAccountSessionsAsync(account.Id, decision.Now, ct);
        }
        Audit(decision, "Identity operator disabled", account.Id, account.Id);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task<IdentityEnrollment> PendingRequestAsync(Guid reference, DateTimeOffset now, CancellationToken ct) =>
        await db.Set<IdentityEnrollment>().SingleOrDefaultAsync(r => r.Id == reference && r.Scope == Scope
            && r.State == "pending" && r.Expires > now, ct) ?? throw new InvalidOperationException("Unknown or expired enrollment.");

    private async Task RevokeAccountSessionsAsync(Guid account, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var session in await db.Set<OperatorSession>()
                     .Where(s => s.Account.Scope == Scope && s.Account.Id == account && !s.Revoked).ToListAsync(ct))
        {
            session.Revoked = true;
            session.RevokedAt = now;
            session.RevocationReason = "local_operator_changed";
        }
    }

    private static void ValidateDecision(ProvisioningDecision decision, string? alias = null)
    {
        if (!InvitationService.Named(decision.Actor) || (alias is not null && (!InvitationService.Named(alias) || alias == decision.Actor))
            || !InvitationService.Safe(decision.Reason))
        {
            throw new ArgumentException("Use a named independent administrator and a bounded non-sensitive reason.");
        }
    }

    private void Audit(ProvisioningDecision decision, string action, Guid reference, Guid? account = null) =>
        db.Add(new AuditEntry
        {
            Scope = Scope,
            Actor = decision.Actor,
            Action = action,
            Reason = decision.Reason,
            At = decision.Now,
            OperatorId = account,
            TraceReference = reference
        });

    private sealed record ProvisioningDecision(string Actor, string Reason, DateTimeOffset Now);
}
