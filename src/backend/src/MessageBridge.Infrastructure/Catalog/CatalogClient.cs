using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MessageBridge.Infrastructure.Providers;
using Microsoft.AspNetCore.DataProtection;

namespace MessageBridge.Infrastructure.Catalog;

public sealed partial class CatalogClient(HttpClient client, CatalogSettings settings, IDataProtectionProvider keys)
{
    public async Task<ProviderTemplate[]> SearchAsync(string name, CancellationToken token)
    {
        if (!Contracts.V2.UtilityWire.ValidId(name))
        {
            throw new CatalogError(400, "Enter a provider template name");
        }
        return (await InventoryAsync(name, null, false, token)).Items;
    }

    public Task<(ProviderTemplate[] Items, string? After)> ApprovedAsync(string? name, string? after, CancellationToken token)
    {
        if (name is { Length: > 0 } && !Contracts.V2.UtilityWire.ValidId(name))
        {
            throw new CatalogError(400, "Enter a provider template name");
        }
        if (after is { Length: > 2048 } || after?.Any(char.IsControl) == true)
        {
            throw new CatalogError(400, "Invalid inventory cursor");
        }
        return InventoryAsync(name, after, true, token);
    }

    private async Task<(ProviderTemplate[] Items, string? After)> InventoryAsync(
        string? name, string? after, bool approved, CancellationToken token)
    {
        if (settings.Simulation)
        {
            var fixtures = CatalogFixtures.Inventory().Where(x => x.Name.Contains(name ?? "", StringComparison.OrdinalIgnoreCase));
            return ([.. fixtures.Where(x => !approved || x.Status == "APPROVED")], null);
        }
        const string fields = "id,name,language,status,category,parameter_format,components,rejected_reason,message_send_ttl_seconds";
        var path = $"{settings.Sender.WabaId}/message_templates?fields={fields}&limit=100";
        if (approved)
        {
            path += "&status=APPROVED";
        }
        if (!string.IsNullOrEmpty(name))
        {
            path += "&name=" + Uri.EscapeDataString(name);
        }
        if (!string.IsNullOrEmpty(after))
        {
            path += "&after=" + Uri.EscapeDataString(after);
        }
        using var request = Request(HttpMethod.Get, path);
        try
        {
            var root = await SendAsync(request, token);
            var rows = root.GetProperty("data").EnumerateArray().Select(ConvertTemplate);
            // Keep requests on the configured WABA. Never follow or expose Meta's paging URL.
            var cursor = approved && root.TryGetProperty("paging", out var paging) &&
                paging.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String
                ? paging.GetProperty("cursors").GetProperty("after").GetString() : null;
            return ([.. rows.Where(x => !approved || x.Status == "APPROVED")], cursor);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
            or KeyNotFoundException or InvalidOperationException)
        {
            throw new CatalogError(502, "Meta inventory is unavailable. Retry the lookup.");
        }
    }

    internal async Task<ProviderTemplate?> ExecuteAsync(Revision r, bool create, CancellationToken token)
    {
        if (settings.Simulation)
        {
            return CatalogFixtures.Observe(r);
        }
        if (!create)
        {
            var rows = await SearchAsync(r.ProviderName, token);
            return rows.SingleOrDefault(x => x.Name == r.ProviderName && x.Language == r.Draft.ProviderLocale);
        }
        if (!settings.ProviderWrites)
        {
            throw new CatalogError(422, "Meta template creation is disabled.");
        }
        string? handle;
        try
        {
            handle = r.Sample == null ? null : await UploadAsync(r, token);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException
            or InvalidOperationException or System.Security.Cryptography.CryptographicException
            or CatalogError { Status: not (422 or 429) })
        {
            throw new CatalogError(422, "Sample preparation failed before submission. Check the sample and Meta configuration.");
        }
        using var request = Request(HttpMethod.Post, $"{settings.Sender.WabaId}/message_templates");
        request.Content = JsonContent.Create(ProviderSchema.Create(r, handle));
        var root = await SendAsync(request, token);
        var id = root.GetProperty("id").GetString();
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new CatalogError(502, "Missing Meta template receipt.");
        }
        return new ProviderTemplate(id, r.ProviderName, r.Draft.ProviderLocale,
            "PENDING", root.TryGetProperty("category", out var category) ? category.GetString() ?? "" : r.Draft.Category,
            "", default, null);
    }

    private async Task<string> UploadAsync(Revision r, CancellationToken token)
    {
        if (settings.MetaAppId.Length == 0 || !settings.MetaAppId.All(char.IsAsciiDigit))
        {
            throw new CatalogError(400, "MissingAppId");
        }
        var bytes = keys.CreateProtector("utility.sample", r.Id.ToString()).Unprotect(r.Sample!);
        var path = $"{settings.MetaAppId}/uploads?file_length={bytes.Length}&file_type={Uri.EscapeDataString(r.SampleType!)}";
        using var open = Request(HttpMethod.Post, path);
        var session = (await SendAsync(open, token)).GetProperty("id").GetString();
        if (session == null || !session.StartsWith("upload:", StringComparison.Ordinal) || session.Contains('/'))
        {
            throw new CatalogError(502, "UploadUnavailable");
        }
        using var upload = Request(HttpMethod.Post, session);
        upload.Headers.Add("file_offset", "0");
        upload.Headers.Authorization = new AuthenticationHeaderValue("OAuth", Token(settings.Sender));
        upload.Content = new ByteArrayContent(bytes);
        var handle = (await SendAsync(upload, token)).GetProperty("h").GetString();
        return !string.IsNullOrWhiteSpace(handle) ? handle : throw new CatalogError(502, "UploadUnavailable");
    }

    public static bool CatalogAccess(WhatsAppOptions sender)
    {
        ArgumentNullException.ThrowIfNull(sender);
        if (sender.Mode != WhatsAppMode.MetaLive)
        {
            return sender.Mode is WhatsAppMode.MetaTest or WhatsAppMode.MetaDev &&
                new WhatsAppOptionsValidator().Validate(null, sender).Succeeded;
        }
        return sender.Live.Identified(sender) && sender.Live.CatalogToken is { Length: >= 32 } token &&
            !token.Any(char.IsWhiteSpace) && sender.TokenEnvironmentVariable != sender.Live.CatalogTokenVariable &&
            (sender.TokenEnvironmentVariable.Length == 0 || token != sender.Token);
    }

    private static string? Token(WhatsAppOptions sender) =>
        sender.Mode == WhatsAppMode.MetaLive ? sender.Live.CatalogToken : sender.Token;

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var sender = settings.Sender;
        if (!CatalogAccess(sender))
        {
            throw new CatalogError(method == HttpMethod.Post ? 422 : 502, "Meta access is unavailable. Check the provider configuration.");
        }
        var request = new HttpRequestMessage(method, $"https://graph.facebook.com/{sender.GraphVersion}/{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(sender));
        return request;
    }

    private async Task<JsonElement> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        using var response = await client.SendAsync(request, token);
        JsonElement result = default;
        try
        {
            result = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(token));
        }
        catch (JsonException) when (!response.IsSuccessStatusCode)
        {
            // A non-JSON error still carries an HTTP status and possibly Retry-After.
        }

        var error = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("error", out var e) ? e : default;
        var code = ErrorNumber(error, "code");
        var status = response.StatusCode;
        // Graph rate limits can arrive on other statuses. A matching subcode alone never authorizes a retry.
        if (status == HttpStatusCode.TooManyRequests || code is 4 or 80007 or 80008)
        {
            var retry = response.Headers.RetryAfter;
            var delay = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow;
            throw new CatalogError(429, $"Meta rate limit reached {Evidence(status, code, error)}.", delay);
        }
        if ((int)status is >= 400 and < 500 &&
            status is not (HttpStatusCode.RequestTimeout or HttpStatusCode.Conflict or (HttpStatusCode)425))
        {
            if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("is_transient", out var transient)
                && transient.ValueKind == JsonValueKind.True)
            {
                throw new CatalogError(502, "Temporary Meta error. Retry the lookup.");
            }
            throw new CatalogError(422, $"Meta refused the request {Evidence(status, code, error)}");
        }
        response.EnsureSuccessStatusCode();
        return result;
    }

    private static int? ErrorNumber(JsonElement error, string key) =>
        error.ValueKind == JsonValueKind.Object && error.TryGetProperty(key, out var field) &&
        field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out var n) ? n : null;

    private static string Evidence(HttpStatusCode status, int? code, JsonElement error)
    {
        // Never echo provider text, request URLs or examples in the catalog, audit or dashboard.
        var reason = $"(HTTP {(int)status})";
        if (code != null)
        {
            reason += $" code {code}";
        }
        if (ErrorNumber(error, "error_subcode") is int subcode)
        {
            reason += $" error_subcode {subcode}";
            if (subcode == 2388148)
            {
                reason += ". Authentication requires exactly one OTP button. Create a corrected revision.";
            }
            if (subcode == 2388293)
            {
                reason += ". Too many variables for this body. Add fixed words or remove variables.";
            }
        }
        return reason;
    }

    private static ProviderTemplate ConvertTemplate(JsonElement e)
    {
        string Field(string key) => e.TryGetProperty(key, out var value) ? value.GetString() ?? "" : "";
        var reason = Field("rejected_reason");
        return new ProviderTemplate(Field("id"), Field("name"), Field("language"), Field("status"), Field("category"),
            e.TryGetProperty("parameter_format", out _) ? Field("parameter_format") : "POSITIONAL",
            e.GetProperty("components"), Contracts.V2.UtilityWire.ValidId(reason) ? reason : null,
            ErrorNumber(e, "message_send_ttl_seconds"));
    }
}
