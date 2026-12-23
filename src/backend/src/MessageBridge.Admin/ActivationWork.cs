using MessageBridge.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Sankrav.Identity.Client;

namespace MessageBridge.Admin;

internal sealed partial class IdentityWorkStore
{
    private IQueryable<IdentityActivation> Activations()
    {
        var part = Partition;
        var client = config["OperatorIdentity:ClientId"];
        return db.Set<IdentityActivation>().Where(a => a.Scope == part.Scope && a.Issuer == part.Issuer
            && a.Product == part.Product && a.ClientId == client);
    }

    private bool WindowOpen(DateTimeOffset now) =>
        config.GetValue<DateTimeOffset?>("OperatorIdentity:ActivationUntil") is { } until
        && until > now && until <= now.AddMinutes(30);

    private async Task<IdentityActivation?> ActivationLinkAsync(IdentitySignalWork work, DateTimeOffset now, CancellationToken ct)
    {
        if (work.Type != "LinkEstablished" || !WindowOpen(now) || assignment?.Generation != work.Generation)
        {
            return null;
        }
        return await Activations().SingleOrDefaultAsync(a => a.Id == work.LinkId && a.Generation == work.Generation
            && a.Subject == work.Subject && a.Ended == null && a.Expires > now && a.Approved != null && a.Linked == null, ct);
    }

    private async Task<bool> ApplyActivationAsync(IdentitySignalWork work, DateTimeOffset now, CancellationToken ct)
    {
        if (await ActivationLinkAsync(work, now, ct) is not { } grant)
        {
            return false;
        }
        // A test link never attests to protected business history.
        grant.Linked = now;
        return true;
    }

    internal async Task ReportSignInAsync(AssignedIdentity assigned, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (!WindowOpen(now) || assigned.Generation is not { } generation)
        {
            return;
        }
        var part = Partition;
        var grant = await Activations().Where(a => a.Generation == generation && a.Expires > now && a.Ended == null
            && a.Verified != null && a.Linked != null && a.Reported == null
            && db.Set<IdentityStream>().Any(s => s.Scope == part.Scope && s.Issuer == part.Issuer && s.Product == part.Product
                && !s.Quarantined && !s.Uncertain))
            .OrderBy(a => a.Verified).FirstOrDefaultAsync(ct);
        if (grant == null)
        {
            return;
        }
        try
        {
            await assigned.ReportAsync(generation, ct);
        }
        catch (IdentityClientException)
        {
            // Retry the same generation without delaying revocations or other inbox work.
            return;
        }
        grant.Reported = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
    }

    private async Task ExpireActivationsAsync(DateTimeOffset now, CancellationToken ct)
    {
        var generation = assignment?.Generation;
        var closed = !WindowOpen(now);
        foreach (var grant in await Activations().Where(a => a.Ended == null && (closed || a.Expires <= now
            || generation != null && a.Generation != generation))
            .OrderBy(a => a.Expires).Take(100).ToListAsync(ct))
        {
            grant.Ended = now;
        }
        var cutoff = now.AddDays(-37);
        db.RemoveRange(await Activations().Where(a => a.Ended < cutoff).OrderBy(a => a.Ended).Take(100).ToListAsync(ct));
    }
}
