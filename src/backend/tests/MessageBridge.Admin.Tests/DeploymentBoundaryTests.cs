using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sankrav.Identity.Client;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class DeploymentBoundaryTests
{
    [Fact]
    public async Task Operator_credentials_require_a_pinned_reference_and_read_rotated_material_without_caching()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
            var refs = new IdentityCredentialReferences
            {
                Redemption = "redeem",
                Signals = "signals",
                Status = "status",
                Delivery = "events"
            };
            var source = new AdminSecretSource(config, Options.Create(new IdentityClientOptions { CredentialReferences = refs }));
            await Should.ThrowAsync<IdentityClientException>(async () => await source.GetAsync("redeem", default));
            config["OperatorIdentity:SecretDirectory"] = directory.FullName;
            await Should.ThrowAsync<IdentityClientException>(async () => await source.GetAsync("../unknown", default));
            await Should.ThrowAsync<IdentityClientException>(async () => await source.GetAsync("events", default));
            foreach (var name in new[] { refs.Redemption, refs.Status, refs.Delivery, refs.Signals })
            {
                var file = Path.Combine(directory.FullName, name);
                foreach (var value in new[] { "short", new string('x', 1025), new string('a', 33) + "\tbad" })
                {
                    await File.WriteAllTextAsync(file, value);
                    await Should.ThrowAsync<IdentityClientException>(async () => await source.GetAsync(name, default));
                }
                foreach (var value in new[] { new string('a', 32), new string('b', 48) })
                {
                    await File.WriteAllTextAsync(file, value + "\n");
                    (await source.GetAsync(name, default)).ShouldBe(value);
                }
            }
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task Operator_admission_and_sensitive_actions_freeze_independently_without_disabling_the_receiver()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var client = host.Browser(false);
        await AdminHost.SignInAsync(client, "alpha");
        var config = host.Services.GetRequiredService<IConfiguration>();
        config["OperatorIdentity:SensitiveActionsPaused"] = "true";
        var intent = new { method = "GET", target = "/v1/audit", body = (string?)null, requestId = Guid.NewGuid() };
        using var denied = await ProofBrowserHandler.SendJsonAsync(client, "/v1/session/proofs", intent);
        denied.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await client.GetAsync("/v1/audit")).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await client.GetAsync("/v1/templates")).EnsureSuccessStatusCode();
        config["OperatorIdentity:AdmissionPaused"] = "true";
        (await client.GetAsync("/v1/session")).EnsureSuccessStatusCode();
        config["OperatorIdentity:ReceiverPort"] = "5443";
        (await client.PostAsync("/internal/identity/events", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.PostAsync("/internal/identity/backchannel-logout", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        using var other = host.Browser(false);
        await Should.ThrowAsync<HttpRequestException>(() => AdminHost.AuthenticateAsync(other, "beta"));
    }

    [Theory]
    [InlineData("PUT", "/v1/session")]
    [InlineData("GET", "/v1/unknown")]
    [InlineData("POST", "/v1/templates")]
    [InlineData("GET", "//foreign/v1/audit")]
    [InlineData("GET", "/v1/audit#hidden")]
    [InlineData("DELETE", "/v1/audit")]
    [InlineData("PATCH", "/v1/audit")]
    [InlineData("TRACE", "/v1/audit")]
    [InlineData("POST", "")]
    public async Task Proof_cannot_be_issued_for_unknown_or_misclassified_requests(string method, string target)
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var client = host.Browser(false);
        await AdminHost.SignInAsync(client, "alpha");
        var intent = new { method, target, body = (string?)null, requestId = Guid.NewGuid() };
        using var denied = await ProofBrowserHandler.SendJsonAsync(client, "/v1/session/proofs", intent);
        denied.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Empty_operation_ids_get_bodies_and_oversize_targets_are_not_authorized()
    {
        await using var host = new AdminHost();
        await host.SeedAsync();
        using var client = host.Browser(false);
        await AdminHost.SignInAsync(client, "alpha");
        var request = new { method = "GET", target = "/v1/audit", body = "", requestId = Guid.Empty };
        foreach (var intent in new[] { request, request with { requestId = Guid.NewGuid(), body = "{}" },
            request with { requestId = Guid.NewGuid(), target = new string('x', 4097) } })
        {
            using var response = await ProofBrowserHandler.SendJsonAsync(client, "/v1/session/proofs", intent);
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }
    }

    [Fact]
    public async Task Browser_admission_is_bounded_by_network_source()
    {
        await using var host = new AdminHost();
        using var client = host.Browser(false);
        for (var n = 0; n < 30; n++)
        {
            (await client.PostAsync("/auth/identity/start", null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }
        using var limited = await client.PostAsync("/auth/identity/start", null);
        limited.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        var limitedCache = limited.Headers.CacheControl.ShouldNotBeNull();
        limitedCache.NoStore.ShouldBeTrue();
        limited.Headers.GetValues("Content-Security-Policy").Single().ShouldContain("default-src 'self'");
        limited.Headers.GetValues("Referrer-Policy").Single().ShouldBe("no-referrer");
        limited.Headers.GetValues("X-Content-Type-Options").Single().ShouldBe("nosniff");
        (await client.GetAsync("/auth/start")).EnsureSuccessStatusCode();
    }
}
