using System.Net.Http.Headers;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Providers;

namespace MessageBridge.Infrastructure.Delivery;

internal sealed class MediaClient(HttpClient http, CatalogSettings settings)
{
    public async Task<string> UploadAsync(RegisteredFile file, byte[] bytes, CancellationToken token)
    {
        if (settings.Simulation)
        {
            return "simulation-" + Guid.NewGuid().ToString("N");
        }
        using var request = Request(HttpMethod.Post, $"{settings.Sender.PhoneNumberId}/media");
        var body = new MultipartFormDataContent();
        request.Content = body;
        using var product = new StringContent("whatsapp");
        using var mime = new StringContent(file.Mime);
        body.Add(product, "messaging_product");
        body.Add(mime, "type");
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(file.Mime);
        body.Add(content, "file", file.Filename);
        using var response = await http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        using var result = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        if (result.RootElement.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } value && value.All(char.IsAsciiDigit))
        {
            return value;
        }
        throw new CatalogError(502, "MediaUnavailable");
    }

    public async Task DeleteAsync(string id, CancellationToken token)
    {
        if (!settings.Simulation)
        {
            using var request = Request(HttpMethod.Delete, id);
            using var response = await http.SendAsync(request, token);
            if (response.StatusCode != System.Net.HttpStatusCode.NotFound)
            {
                response.EnsureSuccessStatusCode();
            }
        }
    }

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var sender = settings.Sender;
        var live = sender.Mode == WhatsAppMode.MetaLive && sender.Live.Credentials(sender) &&
            (method == HttpMethod.Delete || sender.Live.Open);
        if (!live && (sender.Mode is not (WhatsAppMode.MetaTest or WhatsAppMode.MetaDev) ||
            new WhatsAppOptionsValidator().Validate(null, sender).Failed))
        {
            throw new CatalogError(403, "SubmissionBlocked");
        }
        var request = new HttpRequestMessage(method, $"https://graph.facebook.com/{sender.GraphVersion}/{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sender.Token);
        return request;
    }
}
