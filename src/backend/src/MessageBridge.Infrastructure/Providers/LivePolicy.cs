using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;

namespace MessageBridge.Infrastructure.Providers;

// Operations supplies a time-limited allowlist. An empty list leaves intake and reconciliation available.
public sealed record LiveApproval(string Application, string Tenant, Guid Revision, string ConsentRef,
    string MessageId, DateTimeOffset Until);

public sealed class LivePolicy
{
    public bool Enabled { get; set; }
    public string Account { get; set; } = "";
    public string Sender { get; set; } = "";
    public string Release { get; set; } = "";
    public string CatalogTokenVariable { get; set; } = "";
    public LiveApproval[] Approvals { get; set; } = [];

    internal static bool Asset(string value) => value.Length is >= 5 and <= 25 && value[0] != '0' && value.All(char.IsAsciiDigit);

    internal bool Identified(WhatsAppOptions options) =>
        options.Mode == WhatsAppMode.MetaLive && Asset(Account) && Asset(Sender) &&
        options.WabaId == Account && options.PhoneNumberId == Sender && options.GraphVersion == "v25.0" &&
        options.AllowedTestRecipient.Length == 0 && options.AllowedTestSenderId.Length == 0;

    internal bool Credentials(WhatsAppOptions options) =>
        Identified(options) && !string.IsNullOrWhiteSpace(options.TokenEnvironmentVariable) &&
        !string.IsNullOrWhiteSpace(options.DigestKeyEnvironmentVariable) &&
        options.TokenEnvironmentVariable != CatalogTokenVariable &&
        options.Token is { Length: >= 32 } token && !token.Any(char.IsWhiteSpace) &&
        options.DigestKey is { Length: >= 32 } digest && digest != token && token != CatalogToken;

    internal string? CatalogToken => string.IsNullOrEmpty(CatalogTokenVariable) ? null :
        Environment.GetEnvironmentVariable(CatalogTokenVariable);

    internal bool Open => Enabled && UtilityWire.ValidId(Release) &&
        Environment.GetEnvironmentVariable("MESSAGEBRIDGE_LIVE_RELEASE") == Release;

    // Called only after the governed attempt, template and dispatch have committed.
    internal static object AfterAuthorization(CatalogSettings settings, SendUtilityCommand command,
        Application.Providers.WhatsAppMessage message, object template) =>
        settings.Sender.Mode == WhatsAppMode.MetaDev && settings.Environment == "dev" && settings.Rules.Enabled &&
        command.ApplicationOnly && command.MessageId == message.MessageId && command.PhoneNumber == message.RecipientPhoneNumber
            ? new GovernedDevTemplate(message, template, command.ApplicationId) : template;

    internal static bool Allowed(CatalogSettings settings, SendUtilityCommand c, Guid revision) => settings.Simulation ||
        (settings.Sender.Mode == WhatsAppMode.MetaLive && settings.Sender.Live.Permits(settings, c, revision)) ||
        (settings.Sender.Mode == WhatsAppMode.MetaDev && settings.Environment == "dev" && settings.Rules.Enabled &&
            c.ApplicationOnly && c.TenantId.Length == 0 && settings.Sender.DevApplications.Contains(c.ApplicationId) &&
            revision != Guid.Empty && c.HasTemplateRevision && c.TemplateRevision > 0 &&
            UtilityWire.ValidId(c.ConsentRef) && UtilityWire.ValidId(c.TransactionRef) &&
            new WhatsAppOptionsValidator().Validate(null, settings.Sender).Succeeded) ||
        (settings.Sender.Mode == WhatsAppMode.MetaTest && c.PhoneNumber == settings.Sender.AllowedTestRecipient &&
            new WhatsAppOptionsValidator().Validate(null, settings.Sender).Succeeded);

    internal bool Permits(CatalogSettings settings, SendUtilityCommand command, Guid revision) =>
        Open && settings.Rules.Enabled && settings.Environment == "production" && Credentials(settings.Sender) &&
        revision != Guid.Empty && command.HasTemplateRevision && Approvals.Any(a =>
            a.Application == command.ApplicationId && a.Tenant == command.TenantId && a.Revision == revision &&
            a.ConsentRef == command.ConsentRef && a.MessageId == command.MessageId && a.Until > DateTimeOffset.UtcNow);
}
