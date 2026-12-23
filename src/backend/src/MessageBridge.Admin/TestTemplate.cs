using Google.Protobuf.WellKnownTypes;
using MessageBridge.Application.Templates;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Admin;

internal static class TestTemplate
{
    private static Timestamp TestExpiry(Draft draft, DateTimeOffset now) =>
        Timestamp.FromDateTimeOffset(now.AddMinutes(Math.Min(5, draft.Authentication?.ExpirationMinutes ?? 5)));

    internal static async Task<SendUtilityCommand> CreateAsync(TestRequest request, Revision revision, TemplateCatalog catalog,
        CatalogSettings settings, IConfiguration config)
    {
        var now = DateTimeOffset.UtcNow;
        var managed = request.ApplicationId != TestMessages.Application;
        var product = await catalog.Products.SingleOrDefaultAsync(p => p.ApplicationId == request.ApplicationId);
        if (product == null || !product.Enabled || !product.Allows(managed ? "" : TestMessages.Tenant))
        {
            throw new CatalogError(409, "Choose an enabled application with a test route.");
        }
        if (revision.Version != request.Version ||
            !revision.Eligible(now, settings.FreshMinutes) || !settings.Locales.Contains(revision.Locale) ||
            !await catalog.Grants.AnyAsync(g => g.ApplicationId == request.ApplicationId && g.Current == revision.Id))
        {
            throw new CatalogError(409, "Reload the template and check its status and application access for this revision.");
        }
        var draft = revision.Draft;
        if (!string.Equals(request.Template, draft.Category, StringComparison.OrdinalIgnoreCase))
        {
            throw new CatalogError(409, "Confirm the selected template category.");
        }
        var reference = request.RequestId.ToString();
        var command = new SendUtilityCommand
        {
            ApplicationId = request.ApplicationId,
            TenantId = managed ? "" : TestMessages.Tenant,
            MessageId = reference,
            CorrelationId = reference,
            TransactionRef = reference,
            ConsentRef = "operator-" + reference,
            TemplateId = revision.Key,
            TemplateCategory = draft.Category,
            TemplateRevision = revision.Number,
            LanguageCode = revision.Locale,
            PhoneNumber = settings.Sender.AllowedTestRecipient,
            RequestedAtUtc = Timestamp.FromDateTimeOffset(now),
            ExpiresAtUtc = TestExpiry(draft, now),
            HeaderParameters = { draft.HeaderFields.Select(f => new ComponentValue { Name = f.Name, Value = f.Example }) },
            BodyParameters = { draft.BodyFields.Select(f => new ComponentValue { Name = f.Name, Value = f.Example }) }
        };
        if (managed)
        {
            command.ApplicationOnly = true;
        }
        foreach (var button in draft.Buttons)
        {
            if (button.Type == "URL" && revision.Variant == "SecureLink")
            {
                command.Document = new Document { DeliveryMode = "SecureLink", Url = button.Prefix + button.Example };
                continue;
            }
            command.Buttons.Add(new ButtonValue { Index = button.Index, Type = button.Type, Value = button.Example });
        }
        if (revision.Variant is "Image" or "Attachment")
        {
            var file = config["Admin:TestFiles:" + revision.Variant];
            if (!UtilityWire.ValidId(file))
            {
                throw new CatalogError(422, "Register and configure a synthetic test file for this format first.");
            }
            command.Document = new Document { DeliveryMode = revision.Variant, ObjectRef = file };
        }
        if (!UtilityWire.Valid(command, now) || TemplateSchema.Validate(draft, Components.Map(command), product.Prefixes) != null)
        {
            throw new CatalogError(422, "Check saved examples, language and approved button prefixes.");
        }
        return command;
    }
}
