using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Sankrav.Identity.Client;

namespace MessageBridge.Admin.Tests.Identity;

public sealed class PublisherHostTests
{
    private const string Receiver = "https://messages-receiver.sankrav.test";

    private static WebApplicationBuilder CreateBuilder()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var config = builder.Configuration;
        config["MessageBridge:WhatsApp:Mode"] = "Simulated";
        config["OperatorIdentity:Mode"] = "Publisher";
        config["OperatorIdentity:Issuer"] = FederatedTestProtocol.Issuer;
        config["OperatorIdentity:Product"] = FederatedTestProtocol.Product;
        config["OperatorIdentity:ClientId"] = FederatedTestProtocol.Client;
        config["OperatorIdentity:PublicOrigin"] = FederatedTestProtocol.Origin;
        config["OperatorIdentity:ReceiverOrigin"] = Receiver;
        config["OperatorIdentity:ReceiverPort"] = "5187";
        config["OperatorIdentity:ReportApplication"] = "true";
        config["OperatorIdentity:Publisher"] = PublisherStub.Address;
        config["OperatorIdentity:Workload"] = "messages-test";
        return builder;
    }

    [Theory]
    [InlineData("SecretDirectory", "/secrets")]
    [InlineData("CredentialReferences:Status", "file-credential")]
    [InlineData("ReportApplication", "false")]
    [InlineData("ReceiverOrigin", FederatedTestProtocol.Origin)]
    [InlineData("ReceiverPort", "0")]
    [InlineData("Product", "messages-metatest")]
    public void InvalidDeploymentRejectedBeforeLoadingCredentials(string setting, string value)
    {
        var builder = CreateBuilder();
        builder.Configuration["Admin:KeyDirectory"] = "keys";
        builder.Configuration["OperatorIdentity:" + setting] = value;
        var error = Assert.Throws<InvalidOperationException>(() => Hosting.Register(builder));
        Assert.Contains("Invalid Publisher deployment", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublicRoutesFollowTheActiveAssignmentWithoutRestarting()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var builder = CreateBuilder();
            ConfigureWorkload(builder, directory.FullName);
            Hosting.Register(builder);
            // Drive refresh explicitly, without background polling or an external database.
            builder.Services.RemoveAll<IHostedService>();
            await using var fixture = new ReconciliationFixture();
            builder.Services.AddSingleton<MessageBridgeDbContext>(fixture.Db);
            builder.Services.AddSingleton<PublisherStub>();
            builder.Services.AddHttpClient("SankravBinding")
                .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<PublisherStub>());
            await using var app = builder.Build();
            _ = app.Services.GetRequiredService<X509Certificate2>();
            Hosting.Pipeline(app);
            await app.StartAsync();
            using var browser = app.GetTestClient();
            browser.BaseAddress = new Uri(FederatedTestProtocol.Origin);
            await VerifyRoutesAsync(browser, app.Services);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private static void ConfigureWorkload(WebApplicationBuilder builder, string directory)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=messages-test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        var certPath = Path.Combine(directory, "workload.crt");
        var keyPath = Path.Combine(directory, "workload.key");
        File.WriteAllText(certPath, certificate.ExportCertificatePem());
        File.WriteAllText(keyPath, key.ExportPkcs8PrivateKeyPem());
        builder.Configuration["Admin:KeyDirectory"] = directory;
        builder.Configuration["OperatorIdentity:ClientCertificate"] = certPath;
        builder.Configuration["OperatorIdentity:ClientPrivateKey"] = keyPath;
    }

    private static async Task VerifyRoutesAsync(HttpClient browser, IServiceProvider services)
    {
        foreach (var path in new[] { "/join", "/auth/logout-callback", "/auth/identity/callback" })
        {
            using var probe = new HttpRequestMessage(HttpMethod.Head, path);
            using var response = await browser.SendAsync(probe);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync(Receiver + "/v1/session")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/internal/identity/events")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await browser.GetAsync("/v1/session")).StatusCode);

        var stub = services.GetRequiredService<PublisherStub>();
        stub.Assign(7);
        await using var scope = services.CreateAsyncScope();
        var assigned = scope.ServiceProvider.GetRequiredService<AssignedIdentity>();
        await assigned.RefreshAsync(default);
        Assert.Equal(7, assigned.Generation);
        Assert.Same(assigned, scope.ServiceProvider.GetRequiredService<IIdentityAssignment>());
        Assert.Same(assigned, scope.ServiceProvider.GetRequiredService<IProductIdentityClient>());
        Assert.Same(assigned, scope.ServiceProvider.GetRequiredService<IInvitationClient>());
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/v1/session")).StatusCode);

        stub.Assign(0);
        await services.GetRequiredService<IdentityRuntime>().RefreshAsync(default);
        Assert.Null(assigned.Current);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await browser.GetAsync("/v1/session")).StatusCode);
    }
}
