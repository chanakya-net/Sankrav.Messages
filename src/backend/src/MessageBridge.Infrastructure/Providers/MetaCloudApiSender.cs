using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageBridge.Application.Providers;
using MessageBridge.Contracts.V1;
using Microsoft.Extensions.Options;

namespace MessageBridge.Infrastructure.Providers;

internal sealed record GovernedDevTemplate(WhatsAppMessage Message, object Template, string Application)
{
    public override string ToString() => "Governed Dev template";
}

public sealed partial class MetaCloudApiSender(HttpClient client, IOptions<WhatsAppOptions> settings) : IWhatsAppMessageSender
{
    private static readonly string[] OrderKeys = ["1", "2", "3"];

    public async Task<WhatsAppReceipt> SendAsync(WhatsAppMessage message, string tenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var options = settings.Value;
        if (options.Mode == WhatsAppMode.Simulated)
        {
            return new(WhatsAppOutcome.Simulated);
        }

        if (IsBlocked(message, options))
        {
            return new(WhatsAppOutcome.Blocked, "WhatsApp.Policy");
        }

        var template = CreateTemplate(message, options);
        if (template is null)
        {
            return new(WhatsAppOutcome.Blocked, "WhatsApp.Policy");
        }

        return await SubmitAsync(message, template, cancellationToken);
    }

    internal async Task<WhatsAppReceipt> SubmitAsync(WhatsAppMessage message, object template, CancellationToken cancellationToken)
    {
        var options = settings.Value;
        if (options.Mode == WhatsAppMode.Simulated)
        {
            return new(WhatsAppOutcome.Simulated);
        }
        if (!Permitted(options, message, template) ||
            new WhatsAppOptionsValidator().Validate(null, options).Failed)
        {
            return new(WhatsAppOutcome.Blocked, "WhatsApp.Policy");
        }
        cancellationToken.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"https://graph.facebook.com/{options.GraphVersion}/{options.PhoneNumberId}/messages");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);
        request.Content = JsonContent.Create(new
        {
            messaging_product = "whatsapp",
            to = message.RecipientPhoneNumber[1..],
            type = "template",
            template = template is GovernedDevTemplate approved ? approved.Template : template,
            biz_opaque_callback_data = message.CallbackReference.ToString("N")
        });

        try
        {
            using var response = await client.SendAsync(request, cancellationToken);
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
            var root = document.RootElement;
            if (response.IsSuccessStatusCode)
            {
                if (root.TryGetProperty("messages", out var messages) && messages.GetArrayLength() > 0 &&
                    messages[0].TryGetProperty("id", out var id) && !string.IsNullOrWhiteSpace(id.GetString()))
                {
                    return new(WhatsAppOutcome.Accepted, ProviderId: id.GetString(),
                        AcceptedAt: DateTimeOffset.UtcNow, ProviderStatus: SafeValue(messages[0], "message_status"));
                }

                return new(WhatsAppOutcome.Held, "WhatsApp.MissingId");
            }

            if (root.TryGetProperty("error", out var error))
            {
                var code = Number(error, "code");
                var definitive = (int)response.StatusCode is >= 400 and < 500 and not 408 && code.HasValue;
                return new(definitive ? WhatsAppOutcome.Rejected : WhatsAppOutcome.Held,
                    definitive ? "WhatsApp.Rejected" : "WhatsApp.Ambiguous",
                    ProviderCode: code, ProviderSubcode: Number(error, "error_subcode"),
                    TraceReference: SafeValue(error, "fbtrace_id"))
                {
                    RetryAfter = response.Headers.RetryAfter?.Date ?? DateTimeOffset.UtcNow + response.Headers.RetryAfter?.Delta
                };
            }
            return new(WhatsAppOutcome.Held, "WhatsApp.Ambiguous");
        }
        catch (OperationCanceledException)
        {
            return new(WhatsAppOutcome.Held, cancellationToken.IsCancellationRequested
                ? "WhatsApp.Interrupted" : "WhatsApp.Timeout");
        }
        catch (HttpRequestException)
        {
            return new(WhatsAppOutcome.Held, "WhatsApp.Network");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException)
        {
            return new(WhatsAppOutcome.Held, "WhatsApp.MalformedResponse");
        }
    }

    private static bool Permitted(WhatsAppOptions options, WhatsAppMessage message, object template) =>
        options.Mode switch
        {
            WhatsAppMode.MetaTest => message.RecipientPhoneNumber == options.AllowedTestRecipient,
            WhatsAppMode.MetaDev => template is GovernedDevTemplate proof && ReferenceEquals(proof.Message, message) &&
                message.CallbackReference != Guid.Empty && options.DevApplications.Contains(proof.Application) &&
                Governance.ContactPolicy.Phone(message.RecipientPhoneNumber),
            WhatsAppMode.MetaLive => options.Live.Open && options.Live.Credentials(options) &&
                message.CallbackReference != Guid.Empty && options.Live.Approvals.Any(a =>
                    a.MessageId == message.MessageId && a.Until > DateTimeOffset.UtcNow),
            _ => false
        };

    private static bool IsBlocked(WhatsAppMessage message, WhatsAppOptions options)
    {
        var now = DateTimeOffset.UtcNow;
        return options.Mode != WhatsAppMode.MetaTest ||
            options.PhoneNumberId != options.AllowedTestSenderId ||
            message.RecipientPhoneNumber != options.AllowedTestRecipient ||
            message.RequestedAtUtc <= now.AddDays(-1) ||
            message.RequestedAtUtc > now.AddMinutes(5) ||
            message.TemplateLanguage != "en-US" || message.CallbackReference == Guid.Empty ||
            new WhatsAppOptionsValidator().Validate(null, options).Failed;
    }

    private static object? CreateTemplate(WhatsAppMessage message, WhatsAppOptions options)
    {
        var fields = message.TemplateParameters;
        var language = new { code = options.HelloWorldLocale };
        if (message.TemplateName == "hello_world" && fields is null or { Count: 0 })
        {
            return new { name = message.TemplateName, language };
        }
        else if (message.TemplateName == OrderConfirmationTestTemplate.Name &&
                 fields != null && OrderConfirmationTestTemplate.Matches(fields))
        {
            // Protobuf map enumeration order is unspecified. Meta binds these values by position.
            var parameters = OrderKeys.Select(key => new { type = "text", text = fields[key] }).ToArray();
            return new { name = message.TemplateName, language, components = new[] { new { type = "body", parameters } } };
        }
        else
        {
            return null;
        }
    }

    private static int? Number(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var value) && value.TryGetInt32(out var number) ? number : null;

    private static string? SafeValue(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is string text && MatchSafeMetadata().IsMatch(text) ? text : null;
    [GeneratedRegex(@"\A[a-zA-Z0-9_-]{1,128}\z")]
    private static partial Regex MatchSafeMetadata();
}
