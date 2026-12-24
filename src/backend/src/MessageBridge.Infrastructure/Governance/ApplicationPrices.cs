using System.Globalization;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Infrastructure.Governance;

/// <summary>Applies and resolves the price each application pays per message, independently of the global dispatch rules.</summary>
internal sealed class ApplicationPrices(MessageBridgeDbContext db, CatalogSettings settings)
{
    internal sealed record Quote(Rate Rate, MetaRate Cost);

    internal async Task<Quote?> QuoteAsync(Product product, SendUtilityCommand c, DateTimeOffset now)
    {
        var cost = c.PhoneNumber.StartsWith(MetaRates.Prefix, StringComparison.Ordinal)
            ? (await new MetaRates(db, settings).CurrentAsync(now)).Values.SingleOrDefault(r =>
                string.Equals(r.Category, UtilityWire.Category(c), StringComparison.OrdinalIgnoreCase)) : null;
        return cost == null || product.Price(cost.Category) is not decimal price
            ? null : new(Describe(product, cost.Category, price, now), cost);
    }

    internal static Rate Describe(Product product, string category, decimal price, DateTimeOffset now) =>
        new(MetaRates.Prefix, "settings-" + product.SettingsVersion.ToString(CultureInfo.InvariantCulture), price,
            now, DateTimeOffset.MaxValue, DateTimeOffset.MaxValue)
        {
            Market = "IN",
            Category = category,
            Source = "Application"
        };

    internal async Task SaveAsync(Product product, ApplicationPricing? pricing, string actor, string reason)
    {
        if (pricing == null)
        {
            if (product.CredentialVersion == 0)
            {
                throw new CatalogError(400, "Set a price for each message type and a monthly balance.");
            }
            // Clients that do not send prices leave them unchanged.
            return;
        }
        if (!product.Priced && pricing.MonthlyBalance == null)
        {
            throw new CatalogError(400, "Set a monthly balance for this application.");
        }
        var now = await db.NowAsync();
        var rates = await new MetaRates(db, settings).CurrentAsync(now);
        // An unchanged price stays valid even after Meta raises its rate.
        product.UtilityPrice = Check("Utility", product.UtilityPrice, pricing.Utility, rates["Utility"]);
        product.AuthenticationPrice =
            Check("OTP", product.AuthenticationPrice, pricing.Authentication, rates["Authentication"]);
        product.MarketingPrice = Check("Marketing", product.MarketingPrice, pricing.Marketing, rates["Marketing"]);
        if (pricing.MonthlyBalance is decimal balance)
        {
            await new Accounts(db, settings).SetMonthlyAsync(product.ApplicationId, balance, actor, reason, now);
        }
        db.Add(new AuditEntry
        {
            Scope = settings.Scope,
            Actor = actor,
            ApplicationId = product.ApplicationId,
            Action = Summary(pricing),
            Reason = reason
        });
    }

    private static string Summary(ApplicationPricing p)
    {
        var balance = p.MonthlyBalance is decimal b ? FormattableString.Invariant($", monthly balance {b:0.00##}") : "";
        return FormattableString.Invariant(
            $"Prices INR: Utility {p.Utility:0.00##}, OTP {p.Authentication:0.00##}, Marketing {p.Marketing:0.00##}{balance}");
    }

    private static decimal Check(string label, decimal? current, decimal price, MetaRate rate)
    {
        if (price == current)
        {
            return price;
        }
        if (price < rate.Minimum)
        {
            throw new CatalogError(400, FormattableString.Invariant(
                $"The {label} price cannot be below ₹{rate.Minimum:0.0000}, Meta's rate plus GST."));
        }
        return price < 10_000m && decimal.Round(price, 4) == price ? price
            : throw new CatalogError(400, $"Use a {label} price below ₹10,000 with up to four decimals.");
    }
}
