using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Sankrav.Identity.AspNetCore;
using Sankrav.Identity.Client;

namespace MessageBridge.Admin.Tests.Identity;

public sealed class PublisherBindingTests
{
    private static readonly IdentityBindingTrust Trust = new(
        FederatedTestProtocol.Issuer, PublisherStub.Address, "messages-test", [FederatedTestProtocol.Origin],
        "https://messages-receiver.sankrav.test")
    {
        LogoutReturnPath = "/auth/logout-callback",
        AllowInvitations = true,
        AllowEventConfirmation = true
    };

    [Fact]
    public async Task BackgroundClientsRequireTheExpectedActiveGenerationAndExplicitConfirmation()
    {
        using var stub = new PublisherStub(Trust);
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=messages-test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        var services = new ServiceCollection();
        services.AddRuntimeSankravIdentity(Trust, certificate, new IdentityWebRoutes(["/overview"], "/sign-in", "/sign-in"));
        services.AddHttpClient("SankravBinding").ConfigurePrimaryHttpMessageHandler(() => stub);
        await using var provider = services.BuildServiceProvider();
        var runtime = provider.GetRequiredService<IdentityRuntime>();
        var profile = new OperatorProfile(Trust.Issuer, FederatedTestProtocol.Product, FederatedTestProtocol.Client, 60);
        var assigned = new AssignedIdentity(runtime, profile);
        await runtime.RefreshAsync(default);
        Assert.Null(assigned.Current);
        Assert.Throws<IdentityClientException>(() => assigned.RequireCurrent());
        stub.Assign(0);
        await runtime.RefreshAsync(default);
        Assert.Null(assigned.Current);
        Assert.Equal(5, stub.SecretReads);
        stub.Assign(3, false);
        await runtime.RefreshAsync(default);
        Assert.Null(assigned.Current);
        stub.Assign(4);
        await runtime.RefreshAsync(default);
        Assert.Equal(4, assigned.Generation);
        Assert.Null(new AssignedIdentity(runtime, profile with { ClientId = "messages-sim-web-other" }).Current);
        Assert.Null(new AssignedIdentity(runtime, profile with { Product = "messages-metatest" }).Current);
        Assert.Equal(JsonValueKind.Null, stub.LastAck.GetProperty("smoke").ValueKind);
        await VerifyRotationAsync(runtime, profile, assigned, stub);
    }

    private static async Task VerifyRotationAsync(IdentityRuntime runtime, OperatorProfile profile,
        AssignedIdentity assigned, PublisherStub stub)
    {
        await using var fixture = new ReconciliationFixture();
        var attempts = new OperatorAttemptStore(fixture.Db, fixture.Settings, fixture.Time, assigned);
        await attempts.CreateAsync("generation-four", "protected", fixture.Time.GetUtcNow().AddMinutes(5), default);
        await assigned.ReportAsync(4, default);
        Assert.True(stub.LastAck.GetProperty("smoke").GetBoolean());
        stub.Assign(5);
        await runtime.RefreshAsync(default);
        Assert.Null(assigned.Current);
        var replacement = new AssignedIdentity(runtime, profile);
        Assert.Equal(5, replacement.Generation);
        var rotated = new OperatorAttemptStore(fixture.Db, fixture.Settings, fixture.Time, replacement);
        Assert.Null(await rotated.ClaimAsync("generation-four", fixture.Time.GetUtcNow(), default));
        await Assert.ThrowsAsync<IdentityClientException>(() => replacement.ReportAsync(4, default));
        Assert.Equal(JsonValueKind.Null, stub.LastAck.GetProperty("smoke").ValueKind);
        var reports = new PublisherSignIns();
        reports.Record(4);
        await reports.FlushAsync(replacement, default);
        Assert.Equal(JsonValueKind.Null, stub.LastAck.GetProperty("smoke").ValueKind);
        reports.Record(5);
        await reports.FlushAsync(replacement, default);
        Assert.True(stub.LastAck.GetProperty("smoke").GetBoolean());
        stub.Assign(0);
        await runtime.RefreshAsync(default);
        Assert.Null(replacement.Current);
        Assert.Null(new AssignedIdentity(runtime, profile).Current);
    }
}
