using System.Text.Json;
using System.Text.RegularExpressions;
using MessageBridge.Application.Templates;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Catalog;

public static partial class CatalogFixtures
{
    public static Draft Receipt => Example("payment_received", "Payment received",
        "Sankrav · {{merchant}} received your payment of {{amount}} on {{date}}. Your receipt number is {{receipt}}.");

    public static IEnumerable<Draft> Examples()
    {
        yield return Receipt;
        yield return Receipt with { Locale = "en-GB" };
        yield return Receipt with { Variant = "Attachment" };
        var invoice = Example("invoice_ready", "Invoice ready",
            "Sankrav · {{customer}}, your invoice {{invoice}} from {{merchant}} has a total amount of {{total}}.");
        yield return invoice with { Variant = "Attachment" };
        foreach (var product in new[] { "retail", "garage" })
        {
            yield return invoice with
            {
                Variant = "SecureLink",
                Buttons = [new(0, "URL", "View document", Prefix(product), "demo-1042", 256)],
                Proposed = [product]
            };
        }
        yield return Example("payment_due", "Payment due",
            "Sankrav · {{merchant}} has issued invoice {{invoice}} for {{total}}. Your payment is due on {{date}}.");
        yield return Example("order_status", "Order status",
            "Sankrav · {{merchant}} reports that your order {{order}} is {{status}} as of {{time}} today.");
        yield return Example("appointment_reminder", "Appointment reminder",
            "Sankrav · {{merchant}} has scheduled your appointment {{booking}} on {{date}} at {{time}}. Please confirm.") with
        {
            Buttons = [new(0, "QUICK_REPLY", "Confirm", "", "confirm-42", 64)]
        };
        yield return Example("service_update", "Service update",
            "Sankrav · Service update from {{merchant}}. Your job {{job}} is now {{status}}. Next step: {{action}}. " +
            "Please contact us with any questions.");
    }

    private static string Prefix(string app) => $"https://{app}.example.com/invoices/";

    private static Draft Example(string key, string name, string body)
    {
        var variables = Tokens().Matches(body).Select(m => m.Groups[1].Value).Select(n => n switch
        {
            "amount" or "total" => new Variable(n, "Amount", 24, "INR 1,250.00"),
            "date" => new Variable(n, "Date", 32, "15 January 2027"),
            "receipt" => new Variable(n, "Reference", 30, "R-17"),
            "merchant" => new Variable(n, "Text", 64, "Demo Store"),
            "time" => new Variable(n, "Text", 32, "11 AM"),
            "status" => new Variable(n, "Text", 48, "complete"),
            "action" => new Variable(n, "Text", 80, "Collect vehicle"),
            "customer" => new Variable(n, "Text", 64, "Sample Customer"),
            _ => new Variable(n, "Reference", 40, "DEMO-42")
        });
        return new Draft(key, name, $"Notify the merchant's customer about {name}", "en-US", "Text", "", body, "",
            true, [], [.. variables], [], []);
    }

    [GeneratedRegex(@"\{\{(\w+)\}\}")]
    private static partial Regex Tokens();

    internal static ProviderTemplate Observe(Revision r) => new(r.ProviderId ?? r.Id.ToString("N"), r.ProviderName,
        r.Draft.ProviderLocale, "APPROVED", r.Draft.Category, r.Draft.Named ? "NAMED" : "POSITIONAL",
        r.Draft.Authentication is { LibraryTemplateName: not null } auth
            ? LibraryParts(r.Draft.Body, auth)
            : JsonSerializer.SerializeToElement(ProviderSchema.Create(r, "demo")).GetProperty("components"),
        null, r.Draft.Authentication?.DeliverySeconds);

    private static JsonElement LibraryParts(string body, AuthenticationOptions auth)
    {
        var parts = new List<object> { new { type = "BODY", text = body } };
        if (auth.ExpirationMinutes is int expiry)
        {
            parts.Add(new { type = "FOOTER", code_expiration_minutes = expiry });
        }
        parts.Add(new { type = "BUTTONS", buttons = new[] { AuthenticationTemplate.Button(auth) } });
        return JsonSerializer.SerializeToElement(parts);
    }

    internal static IEnumerable<ProviderTemplate> Inventory()
    {
        yield return Observe(new Revision
        {
            Scope = "demo",
            Key = Receipt.Key,
            ProviderName = "sample_receipt",
            ProviderId = "demo-receipt",
            Locale = Receipt.Locale,
            Variant = Receipt.Variant,
            Draft = Receipt
        });
    }

    public static async Task SeedAsync(MessageBridgeDbContext db, CatalogSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(db);
        if (!settings.Simulation || settings.Environment != "local")
        {
            throw new CatalogError(403, "Fixtures are local simulations only");
        }
        var catalog = new TemplateCatalog(db, settings);
        await using var tx = await catalog.LockAsync();
        foreach (var product in new[] { "retail", "garage", "unassigned" })
        {
            if (!await catalog.Products.AnyAsync(p => p.ApplicationId == product))
            {
                db.Add(new Product
                {
                    Scope = settings.Scope,
                    ApplicationId = product,
                    Prefixes = [Prefix(product)],
                    Tenants = ["shop-demo"]
                });
            }
        }
        var existing = await catalog.Revisions.Select(r => r.Key).ToListAsync();
        var number = 0;
        foreach (var d in Examples().Where(d => !existing.Contains(d.Key)))
        {
            db.Add(new Revision
            {
                Scope = settings.Scope,
                Key = d.Key,
                Locale = d.Locale,
                Variant = d.Variant,
                Draft = d,
                Number = d.Variant == "SecureLink" ? ++number : 1
            });
        }
        await catalog.CommitAsync(tx);
    }
}
