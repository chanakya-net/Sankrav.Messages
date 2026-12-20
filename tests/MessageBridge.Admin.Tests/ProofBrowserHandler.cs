using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace MessageBridge.Admin.Tests;

/// <summary>Existing business scenarios prepare real operation grants through the public browser API.</summary>
internal sealed class ProofBrowserHandler : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var target = request.RequestUri!.PathAndQuery;
        var method = request.Method.Method;
        if (OperationPolicyCatalog.Resolve(method, target)?.Kind != OperationPolicyKind.FreshProof
            || request.Headers.Contains("X-Operation-Proof"))
        {
            return await base.SendAsync(request, cancellationToken);
        }

        var requestId = request.Headers.TryGetValues("Idempotency-Key", out var keys)
            && Guid.TryParse(keys.SingleOrDefault(), out var id) ? id : Guid.NewGuid();
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        using var prepare = new HttpRequestMessage(HttpMethod.Post, new Uri(request.RequestUri, "/v1/session/proofs"))
        {
            Content = JsonBody(new { method, target, body, requestId })
        };
        if (request.Headers.TryGetValues("X-CSRF", out var csrf))
        {
            prepare.Headers.Add("X-CSRF", csrf);
        }

        var response = await base.SendAsync(prepare, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // Forward the actual safe denial. No privileged request has been sent.
            return response;
        }

        using (response)
        {
            var proof = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            request.Headers.Add("X-Operation-Proof", proof.GetProperty("grant").GetString());
            request.Headers.Add("X-Operation-Id", requestId.ToString("D"));
        }
        return await base.SendAsync(request, cancellationToken);
    }

    internal static async Task<HttpResponseMessage> SendJsonAsync(HttpClient client, string path, object input)
    {
        using var body = JsonBody(input);
        return await client.PostAsync(path, body);
    }

    private static StringContent JsonBody(object input) =>
        new(JsonSerializer.Serialize(input, JsonSerializerOptions.Web), Encoding.UTF8, "application/json");
}
