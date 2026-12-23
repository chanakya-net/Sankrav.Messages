using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Delivery;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Catalog;

public sealed record FileRegistration(string Tenant, string ObjectRef, string ETag, string Mime, long Length,
    string Filename, string Sha256, DateTimeOffset Expires, bool Clean);

public sealed partial class TemplateCatalog
{
    public async Task RegisterAsync(string app, FileRegistration input)
    {
        ArgumentNullException.ThrowIfNull(input);
        await using var tx = await LockAsync();
        var product = await Products.SingleOrDefaultAsync(p => p.ApplicationId == app);
        if (product == null || !product.Allows(input.Tenant) || !UtilityWire.ValidId(input.ObjectRef) ||
            product.CredentialVersion == 0 && !UtilityWire.ValidId(input.Tenant) ||
            input.ETag.Length > 128 || !input.Sha256.All(char.IsAsciiHexDigit))
        {
            throw new CatalogError(403, "DocumentDenied");
        }
        var file = new RegisteredFile
        {
            Scope = settings.Scope,
            ApplicationId = app,
            TenantId = input.Tenant,
            ObjectRef = input.ObjectRef,
            ETag = input.ETag,
            Sha256 = input.Sha256,
            Mime = input.Mime,
            Filename = input.Filename,
            Length = input.Length,
            Clean = input.Clean,
            Expires = input.Expires.ToUniversalTime()
        };
        var existing = await db.Set<RegisteredFile>().FindAsync(settings.Scope, app, input.Tenant, input.ObjectRef);
        if (!input.Clean && existing != null)
        {
            existing.Clean = false;
        }
        else
        {
            var variant = file.Mime == "application/pdf" ? "Attachment" : "Image";
            if (FileChecks.Check(file, variant, "", settings) is string reason)
            {
                throw new CatalogError(400, reason);
            }
            if (existing != null)
            {
                Check(existing.Clean && existing.ETag == file.ETag && existing.Sha256 == file.Sha256 &&
                    existing.Mime == file.Mime && existing.Filename == file.Filename && existing.Length == file.Length &&
                    existing.Expires.ToUnixTimeMilliseconds() == file.Expires.ToUnixTimeMilliseconds());
                return;
            }
            db.Add(file);
        }
        await CommitAsync(tx);
    }
}
