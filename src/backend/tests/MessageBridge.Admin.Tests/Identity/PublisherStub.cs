using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sankrav.Identity.Client;

namespace MessageBridge.Admin.Tests.Identity;

internal sealed class PublisherStub(IdentityBindingTrust trust) : HttpMessageHandler
{
    internal const string Address = "https://publisher.sankrav.test:8443";
    private const string Product = "messages-sim";
    private const string Client = "messages-sim-web-local";
    private readonly Guid _candidate = Guid.NewGuid();
    // Synthetic and distinct. Each is at least 32 characters.
    private readonly Dictionary<string, string> _secrets = new[]
    {
        "identity--code-redemption--" + Client, "identity--product-invitation--" + Client,
        "identity--status-query--" + Product, "identity--product-signal--" + Product, "identity--event-delivery--" + Product,
    }.ToDictionary(name => name, name => name.PadRight(64, 'x'));
    private object? _profile;

    internal int SecretReads { get; private set; }
    internal JsonElement LastAck { get; private set; }

    internal void Assign(long generation, bool confirm = true) => _profile = new
    {
        candidateId = _candidate,
        workload = trust.Workload,
        generation,
        active = generation > 0,
        issuer = trust.Issuer,
        product = Product,
        clientId = Client,
        redirectUri = trust.PublicOrigins[0] + trust.CallbackPath,
        logoutUri = trust.PublicOrigins[0] + trust.LogoutReturnPath,
        eventEndpoint = trust.ReceiverOrigin + trust.EventPath,
        backchannelLogoutUri = trust.ReceiverOrigin + trust.BackchannelPath,
        scopes = new[] { "openid" },
        invitations = true,
        eventConfirmation = confirm,
        versions = _secrets.ToDictionary(p => p.Key, p => Hash(p.Value)),
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        Assert.Equal(Address, uri.GetLeftPart(UriPartial.Authority)); // Fail on any unexpected host.
        var root = $"/binding/{_candidate}";
        if (request.Method == HttpMethod.Get && uri.AbsolutePath == "/binding")
        {
            return Binding(request);
        }
        if (request.Method == HttpMethod.Get && uri.AbsolutePath.StartsWith(root + "/secrets/", StringComparison.Ordinal)
            && _secrets.TryGetValue(uri.Segments[^1], out var secret))
        {
            SecretReads++;
            return new(HttpStatusCode.OK) { Content = new StringContent(secret) }; // Raw text.
        }
        if (request.Method == HttpMethod.Post && uri.AbsolutePath == root + "/ack")
        {
            LastAck = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            return new(HttpStatusCode.NoContent);
        }
        return new(HttpStatusCode.NotFound);
    }

    private HttpResponseMessage Binding(HttpRequestMessage request)
    {
        if (_profile is null)
        {
            return new(HttpStatusCode.NoContent);
        }
        var tag = $"\"{Hash(JsonSerializer.Serialize(_profile))}\""; // Quotes are part of the tag.
        var response = request.Headers.IfNoneMatch.Any(known => known.Tag == tag)
            ? new HttpResponseMessage(HttpStatusCode.NotModified)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { _profile }) };
        response.Headers.ETag = new(tag);
        return response;
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
