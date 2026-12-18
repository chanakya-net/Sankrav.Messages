using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageBridge.Application.Providers;
using MessageBridge.Contracts.V1;
using Microsoft.Extensions.Options;

namespace MessageBridge.Infrastructure.Providers;

public sealed class MetaCloudApiSender(HttpClient client, IOptions<WhatsAppOptions> settings) : IWhatsAppMessageSender
{
    public async Task<WhatsAppReceipt> SendAsync(WhatsAppMessage message, string tenantId,
        CancellationToken cancellationToken = default)
    {
        var options = settings.Value;
        if (options.Mode == WhatsAppMode.Simulated)
            return new(WhatsAppOutcome.Simulated);
        if (options.Mode != WhatsAppMode.MetaTest ||
            options.PhoneNumberId != options.AllowedTestSenderId ||
            message.RecipientPhoneNumber != options.AllowedTestRecipient ||
            message.RequestedAtUtc <= DateTimeOffset.UtcNow.AddDays(-1) ||
            message.RequestedAtUtc > DateTimeOffset.UtcNow.AddMinutes(5) ||
            message.TemplateLanguage != "en-US" || message.CallbackReference == Guid.Empty ||
            new WhatsAppOptionsValidator().Validate(null, options).Failed)
            return new(WhatsAppOutcome.Blocked, "WhatsApp.Policy");

        var fields = message.TemplateParameters;
        var language = new { code = options.HelloWorldLocale };
        object template;
        if (message.TemplateName == "hello_world" && fields is null or { Count: 0 })
        {
            template = new { name = message.TemplateName, language };
        }
        else if (message.TemplateName == OrderConfirmationTestTemplate.Name &&
                 fields != null && OrderConfirmationTestTemplate.Matches(fields))
        {
            // Protobuf map enumeration order is unspecified. Meta binds these values by position.
            var parameters = new[] { "1", "2", "3" }.Select(key => new { type = "text", text = fields[key] }).ToArray();
            template = new { name = message.TemplateName, language, components = new[] { new { type = "body", parameters } } };
        }
        else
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
            template,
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
                    return new(WhatsAppOutcome.Accepted, ProviderId: id.GetString(),
                        AcceptedAt: DateTimeOffset.UtcNow, ProviderStatus: SafeValue(messages[0], "message_status"));
                return new(WhatsAppOutcome.Held, "WhatsApp.MissingId");
            }

            if (root.TryGetProperty("error", out var error))
            {
                var code = Number(error, "code");
                var definitive = (int)response.StatusCode is >= 400 and < 500 and not 408 && code.HasValue;
                return new(definitive ? WhatsAppOutcome.Rejected : WhatsAppOutcome.Held,
                    definitive ? "WhatsApp.Rejected" : "WhatsApp.Ambiguous",
                    ProviderCode: code, ProviderSubcode: Number(error, "error_subcode"),
                    TraceReference: SafeValue(error, "fbtrace_id"));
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

    private static int? Number(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var value) && value.TryGetInt32(out var number) ? number : null;

    private static string? SafeValue(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is string text && Regex.IsMatch(text, @"\A[a-zA-Z0-9_-]{1,128}\z") ? text : null;
}
