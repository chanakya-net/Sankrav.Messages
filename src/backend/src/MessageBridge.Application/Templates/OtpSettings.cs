using System.Text.RegularExpressions;

namespace MessageBridge.Application.Templates;

public static partial class TemplateSchema
{
    private static void InspectOtpOptions(AuthenticationOptions auth, List<Issue> issues)
    {
        var android = auth.OtpType is "ONE_TAP" or "ZERO_TAP";
        if (!android && auth.OtpType != "COPY_CODE")
        {
            issues.Add(new("otpType", "Choose one OTP action. WhatsApp requires exactly one OTP button.", true));
        }
        if (auth.ZeroTapTermsAccepted != (auth.OtpType == "ZERO_TAP"))
        {
            issues.Add(new("zeroTapTerms", "Acknowledge the WhatsApp terms for zero-tap only.", true));
        }
        if (auth.DeliverySeconds is < 30 or > 900)
        {
            issues.Add(new("deliverySeconds", "Use 30–900 whole seconds or leave the delivery timeout blank.", true));
        }
        if (auth.DeliverySeconds is int seconds && auth.ExpirationMinutes is >= 1 and <= 90 &&
            seconds > auth.ExpirationMinutes * 60)
        {
            issues.Add(new("deliverySeconds", "End delivery retries by the time the code expires.", true));
        }
        if (auth.AutofillText is { Length: > 0 } label &&
            (!android || auth.LibraryTemplateName != null || label.Length > 25 || !ValidPurpose(label)))
        {
            issues.Add(new("autofillText", "Use up to 25 plain characters for a standard Android autofill button.", true));
        }
        var apps = auth.SupportedApps;
        if (apps == null || (android ? apps.Length is < 1 or > 5 : apps.Length != 0))
        {
            issues.Add(new("otpType", "Use one to five Android apps for autofill. Copy code needs no apps.", true));
            return;
        }
        var seen = new HashSet<AndroidApp>();
        for (var i = 0; i < apps.Length; i++)
        {
            var app = apps[i];
            if (app?.PackageName is not { Length: <= 224 } package || !PackageName().IsMatch(package))
            {
                issues.Add(new($"packageName{i}", "Enter an Android package such as com.example.garage.", true));
            }
            if (app?.SignatureHash is not { Length: 11 } hash || !SigningHash().IsMatch(hash))
            {
                issues.Add(new($"signatureHash{i}", "Enter the 11-character app signing hash.", true));
            }
            if (app != null && !seen.Add(app))
            {
                issues.Add(new($"packageName{i}", "Enter each Android package and signing hash pair once.", true));
            }
        }
    }

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z][A-Za-z0-9_]*)+\z")]
    private static partial Regex PackageName();

    [GeneratedRegex(@"\A[A-Za-z0-9+/=]{11}\z")]
    private static partial Regex SigningHash();
}
