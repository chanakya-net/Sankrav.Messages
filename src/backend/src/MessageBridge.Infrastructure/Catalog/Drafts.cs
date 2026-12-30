using MessageBridge.Application.Templates;
using MessageBridge.Infrastructure.Delivery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Catalog;

public sealed partial class TemplateCatalog
{
    public async Task<List<Issue>> InspectAsync(Draft d, bool sample, bool forSubmission = true)
    {
        ArgumentNullException.ThrowIfNull(d);
        if (d.BodyFields.Contains(null!) || d.HeaderFields.Contains(null!) || d.Buttons.Contains(null!))
        {
            throw new CatalogError(400, "Incomplete component definition");
        }
        var apps = await Products.ToListAsync();
        var issues = TemplateSchema.Inspect(d, [.. apps.SelectMany(a => a.Prefixes)], sample);
        if (!LibraryTemplates.Verified(d, libraryKeys, settings.Scope))
        {
            issues.Add(new("category", "Select the original OTP template from the Meta library again.", true));
        }
        if (forSubmission)
        {
            issues.AddRange(TemplateSchema.SubmissionIssues(d));
            if (!settings.Simulation && d.Category != "AUTHENTICATION" && await DuplicateAsync(d))
            {
                issues.Add(new("body", "This body and footer already exist in this language. Reuse the template or change the wording."));
            }
        }
        if (!settings.Locales.Contains(d.Locale))
        {
            issues.Add(new("locale", "Choose a configured locale.", true));
        }
        if (d.Proposed.Except(apps.Select(a => a.ApplicationId)).Any())
        {
            issues.Add(new("proposed", "Unknown application.", true));
        }
        return issues;
    }

    private async Task<bool> DuplicateAsync(Draft draft)
    {
        var known = Revisions.Where(r => r.Locale == draft.Locale && r.Status != "Rejected" &&
            (r.ProviderId != null || r.Status == "Submitting")).Select(r => r.Content);
        await foreach (var content in known.AsAsyncEnumerable())
        {
            var other = System.Text.Json.JsonSerializer.Deserialize<Draft>(content)!;
            if (other.Category != "AUTHENTICATION" && other.Body.Trim() == draft.Body.Trim() && other.Footer.Trim() == draft.Footer.Trim())
            {
                return true;
            }
        }
        return false;
    }

    private static void Validate(List<Issue> issues, bool complete)
    {
        if (issues.Any(i => complete || i.BlocksSave))
        {
            throw new CatalogError(400, "Review highlighted fields", issues);
        }
    }

    public async Task<Revision> SaveAsync(DraftEdit edit, string actor, IDataProtectionProvider keys,
        string? key = null, Guid? id = null)
    {
        ArgumentNullException.ThrowIfNull(edit);
        var d = edit.Draft;
        // Decode up to 10 MB before taking the lock, but still report a stale edit before an unreadable sample.
        var (bytes, unreadable) = ReadSample(edit);
        await using var tx = await LockAsync();
        Revision r;
        if (id.HasValue)
        {
            r = await FindAsync(id.Value);
            Check(r.Version == edit.Version && r.Key == d.Key && r.Locale == d.Locale && r.Variant == d.Variant &&
                r.Status == "Draft" && r.Stop == null && r.Draft.Category == d.Category);
        }
        else
        {
            var existing = Revisions.Where(x => x.Key == d.Key);
            var prior = await existing.OrderByDescending(x => x.Changed).FirstOrDefaultAsync();
            if (key == null && prior != null)
            {
                throw new CatalogError(409, "Key exists. Open it to add a locale or revision.", prior.Id);
            }
            Check(key == null || (key == d.Key && prior != null));
            r = await NewAsync(d);
            db.Add(r);
        }
        if (unreadable != null)
        {
            throw unreadable;
        }
        if (bytes != null)
        {
            r.Sample = keys.CreateProtector("utility.sample", r.Id.ToString()).Protect(bytes);
            r.SampleType = edit.Mime;
        }
        Validate(await InspectAsync(d, r.Sample != null), false);
        r.Draft = d;
        r.Changed = DateTimeOffset.UtcNow;
        if (id.HasValue)
        {
            r.Version++;
        }
        Audit(r, actor, id == null ? "Created" : "Edited");
        await CommitAsync(tx);
        return r;
    }

    private (byte[]? Bytes, Exception? Error) ReadSample(DraftEdit edit)
    {
        if (edit.Sample == null)
        {
            return default;
        }
        try
        {
            var bytes = Convert.FromBase64String(edit.Sample);
            return edit.Mime == null || bytes.Length > settings.Limit(edit.Mime) ||
                !FileChecks.Matches(bytes, edit.Draft.Variant, edit.Mime)
                ? (null, new CatalogError(400, "Invalid synthetic media type, content or size"))
                : (bytes, null);
        }
        catch (FormatException error)
        {
            return (null, error);
        }
    }

    private async Task<Revision> NewAsync(Draft d, string? provider = null)
    {
        var family = await Revisions.FirstOrDefaultAsync(r => r.Key == d.Key);
        if (family != null && family.Draft.Category != d.Category)
        {
            throw new CatalogError(409, "This template ID belongs to a different category. Choose a new ID.");
        }
        var last = await Revisions.Where(r => r.Key == d.Key && r.Locale == d.Locale && r.Variant == d.Variant)
            .MaxAsync(r => (int?)r.Number) ?? 0;
        return new Revision
        {
            Scope = settings.Scope,
            Key = d.Key,
            Locale = d.Locale,
            Variant = d.Variant,
            Draft = d,
            ProviderName = provider ?? $"mb_{d.Key}_{Guid.NewGuid():N}",
            Number = last + 1
        };
    }

    public async Task<CatalogOperation> QueueAsync(Guid id, int version, bool submit, string actor)
    {
        await using var tx = await LockAsync();
        var operation = await QueueLockedAsync(id, version, submit, actor);
        await CommitAsync(tx);
        return operation;
    }

    private async Task<CatalogOperation> QueueLockedAsync(Guid id, int version, bool submit, string actor)
    {
        var r = await FindAsync(id);
        var active = await Operations.OrderBy(o => o.Created).FirstOrDefaultAsync(o => o.RevisionId == id &&
            ((submit && o.Kind == "Create") || (o.State != "Done" && o.State != "Stopped")));
        if (active != null)
        {
            return active;
        }
        Check(r.Stop == null && r.Version == version);
        if (submit)
        {
            Check(r.Status == "Draft" && (settings.Simulation ||
                (settings.ProviderWrites && settings.Sender.Mode is Providers.WhatsAppMode.MetaTest or
                    Providers.WhatsAppMode.MetaDev or Providers.WhatsAppMode.MetaLive)));
            Validate(await InspectAsync(r.Draft, r.Sample != null), true);
            r.Status = "Submitting";
            r.Version++;
            r.Changed = DateTimeOffset.UtcNow;
        }
        else
        {
            Check(r.ProviderId != null && r.Status is not ("Draft" or "Submitting"));
            if (r.NextSync > DateTimeOffset.UtcNow && actor != "system")
            {
                throw new CatalogError(429, "Refresh is in backoff", r.NextSync);
            }
        }
        var op = new CatalogOperation { RevisionId = id, Kind = submit ? "Create" : "Sync" };
        db.Add(op);
        Audit(r, actor, op.Kind);
        return op;
    }
}
