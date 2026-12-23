using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace MessageBridge.Infrastructure.Providers;

public enum WhatsAppMode { Disabled, Simulated, MetaTest, MetaLive, MetaDev }

public sealed class WhatsAppOptions
{
    public const string SectionName = "MessageBridge:WhatsApp";
    public string[] DevApplications { get; set; } = [];
    public LivePolicy Live { get; set; } = new();
    public WhatsAppMode Mode { get; set; }
    public string GraphVersion { get; set; } = "";
    public string PhoneNumberId { get; set; } = "";
    public string WabaId { get; set; } = "";
    public string AllowedTestSenderId { get; set; } = "";
    public string AllowedTestRecipient { get; set; } = "";
    public string TokenEnvironmentVariable { get; set; } = "";
    public string DigestKeyEnvironmentVariable { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 15;
    public string HelloWorldLocale { get; set; } = "en_US";

    internal string? Token => Environment.GetEnvironmentVariable(TokenEnvironmentVariable);
    internal string? DigestKey => Environment.GetEnvironmentVariable(DigestKeyEnvironmentVariable);
}

public sealed partial class WhatsAppOptionsValidator : IValidateOptions<WhatsAppOptions>
{
    public ValidateOptionsResult Validate(string? name, WhatsAppOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.TimeoutSeconds is < 1 or > 60)
        {
            return ValidateOptionsResult.Fail("WhatsApp timeout must be between 1 and 60 seconds.");
        }

        if (options.Mode is WhatsAppMode.Disabled or WhatsAppMode.Simulated)
        {
            return ValidateOptionsResult.Success;
        }

        if (options.Mode == WhatsAppMode.MetaDev)
        {
            return ValidateDev(options);
        }

        if (options.Mode != WhatsAppMode.MetaTest)
        {
            return options.Mode == WhatsAppMode.MetaLive && (!options.Live.Enabled && options.Live.Identified(options) ||
                options.Live.Credentials(options)) ? ValidateOptionsResult.Success :
                ValidateOptionsResult.Fail("Live WhatsApp dispatch is locked.");
        }

        if (options.GraphVersion != "v25.0" || options.HelloWorldLocale != "en_US" ||
            !MatchAssetId().IsMatch(options.PhoneNumberId) ||
            !MatchAssetId().IsMatch(options.WabaId) ||
            options.AllowedTestSenderId != options.PhoneNumberId ||
            !RecipientFormat().IsMatch(options.AllowedTestRecipient) ||
            string.IsNullOrWhiteSpace(options.TokenEnvironmentVariable) ||
            string.IsNullOrWhiteSpace(options.DigestKeyEnvironmentVariable) ||
            options.Token is not { Length: >= 32 } token || token.Any(char.IsWhiteSpace) ||
            options.DigestKey is not { Length: >= 32 } key || key == token)
        {
            return ValidateOptionsResult.Fail("Incomplete or invalid WhatsApp test policy or secret references.");
        }

        return ValidateOptionsResult.Success;
    }

    private static ValidateOptionsResult ValidateDev(WhatsAppOptions options)
    {
        return options.GraphVersion == "v25.0" && LivePolicy.Asset(options.PhoneNumberId) &&
            LivePolicy.Asset(options.WabaId) && options.AllowedTestSenderId.Length == 0 &&
            options.AllowedTestRecipient.Length == 0 && !options.Live.Enabled &&
            options.Live.Account.Length == 0 && options.Live.Sender.Length == 0 && options.Live.Release.Length == 0 &&
            options.Live.CatalogTokenVariable.Length == 0 && options.Live.Approvals.Length == 0 &&
            options.DevApplications.Length > 0 && options.DevApplications.All(Contracts.V2.UtilityWire.ValidApp) &&
            !options.DevApplications.Contains("metatest") && options.DevApplications.Distinct().Count() == options.DevApplications.Length &&
            options.Token is { Length: >= 32 } access && !access.Any(char.IsWhiteSpace) &&
            options.DigestKey is { Length: >= 32 } digest && access != digest
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail("Check the dedicated Dev Meta account, applications and credentials.");
    }

    [GeneratedRegex(@"\A\+[1-9][0-9]{1,14}\z")]
    private static partial Regex RecipientFormat();

    [GeneratedRegex(@"\A[1-9][0-9]{4,24}\z")]
    private static partial Regex MatchAssetId();
}
