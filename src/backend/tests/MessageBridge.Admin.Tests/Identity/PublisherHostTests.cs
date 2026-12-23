using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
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
    [InlineData("ReceiverPort", "65536")]
    [InlineData("CallbackPath", "/wrong")]
    [InlineData("LogoutReturnPath", "/wrong")]
    [InlineData("RequiredMethods:0", "pwd")]
    public void InvalidDeploymentRejectedBeforeLoadingCredentials(string setting, string value)
    {
        var builder = CreateBuilder();
        builder.Configuration["Admin:KeyDirectory"] = "keys";
        builder.Configuration["OperatorIdentity:" + setting] = value;
        var error = Assert.Throws<InvalidOperationException>(() => Hosting.Register(builder));
        Assert.Contains("Invalid Publisher deployment", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Files", 5, 0)]
    [InlineData("Publisher", 40, 0)]
    [InlineData("Publisher", 5, 2)]
    public void ActivationRequiresPublisherAndAShortUtcWindow(string mode, int minutes, int offsetHours)
    {
        var builder = CreateBuilder();
        builder.Configuration["OperatorIdentity:Mode"] = mode;
        var until = DateTimeOffset.UtcNow.AddMinutes(minutes).ToOffset(TimeSpan.FromHours(offsetHours));
        builder.Configuration["OperatorIdentity:ActivationUntil"] = until.ToString("O");
        var error = Assert.Throws<InvalidOperationException>(() => Hosting.Register(builder));
        Assert.Contains("Activation requires Publisher", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Mode", "unknown", "Unknown OperatorIdentity mode")]
    [InlineData("Workload", "", "Missing OperatorIdentity:Workload")]
    [InlineData("Issuer", null, "Missing OperatorIdentity:Issuer")]
    public void UnknownModeAndMissingTrustSettingsFailClosed(string setting, string? value, string message)
    {
        var builder = CreateBuilder();
        builder.Configuration["Admin:KeyDirectory"] = "keys";
        builder.Configuration["OperatorIdentity:" + setting] = value;
        var error = Assert.Throws<InvalidOperationException>(() => Hosting.Register(builder));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public Task PublicRoutesFollowTheActiveAssignmentWithoutRestarting() =>
        WithPublisherAsync(async app =>
        {
            using var browser = app.GetTestClient();
            browser.BaseAddress = new Uri(FederatedTestProtocol.Origin);
            await VerifyReceiverAsync(app.GetTestServer());
            await VerifyRoutesAsync(browser, app.Services);
        });

    [Fact]
    public Task ReconciliationReportsOnlyVerifiedEvidenceOnTheActiveAssignment() =>
        WithPublisherAsync(async app =>
        {
            var services = app.Services;
            var db = services.GetRequiredService<MessageBridgeDbContext>();
            var scope = services.GetRequiredService<CatalogSettings>().Scope;
            using var worker = ActivatorUtilities.CreateInstance<IdentityReconciliationWorker>(services);
            var stub = services.GetRequiredService<PublisherStub>();
            var runtime = services.GetRequiredService<IdentityRuntime>();
            await SeedActivationAsync(db, scope);
            Assert.False(await worker.DrainAsync(default));
            Assert.Null((await db.Set<IdentityActivation>().SingleAsync()).Reported);

            stub.Assign(7);
            await runtime.RefreshAsync(default);
            await worker.DrainAsync(default);
            var grant = await db.Set<IdentityActivation>().SingleAsync();
            Assert.Null(grant.Reported);
            grant.Verified = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
            await worker.DrainAsync(default);
            var reported = (await db.Set<IdentityActivation>().SingleAsync()).Reported;
            Assert.NotNull(reported);
            Assert.True(stub.LastAck.GetProperty("smoke").GetBoolean());
            await worker.DrainAsync(default);
            Assert.Equal(reported, (await db.Set<IdentityActivation>().SingleAsync()).Reported);
        });

    private static async Task SeedActivationAsync(MessageBridgeDbContext db, string scope)
    {
        var now = DateTimeOffset.UtcNow;
        db.Add(new IdentityStream
        {
            Scope = scope,
            Issuer = FederatedTestProtocol.Issuer,
            Product = FederatedTestProtocol.Product,
            Uncertain = false,
            LastSnapshotAt = now
        });
        db.Add(new IdentityActivation
        {
            Scope = scope,
            Issuer = FederatedTestProtocol.Issuer,
            Product = FederatedTestProtocol.Product,
            ClientId = FederatedTestProtocol.Client,
            Generation = 7,
            Subject = "test-subject",
            Sid = "test-sid",
            Expires = now.AddMinutes(5),
            Approved = now,
            Linked = now
        });
        await db.SaveChangesAsync();
    }

    private static async Task WithPublisherAsync(Func<WebApplication, Task> run)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var builder = CreateBuilder();
            ConfigureWorkload(builder, directory.FullName);
            builder.Configuration["OperatorIdentity:ActivationUntil"] = DateTimeOffset.UtcNow.AddMinutes(10).ToString("O");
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
            await run(app);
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

    private static async Task VerifyReceiverAsync(TestServer server)
    {
        foreach (var path in new[] { "/internal/identity/events", "/internal/identity/backchannel-logout", "/internal/identity/other" })
        {
            var result = await server.SendAsync(context =>
            {
                context.Connection.LocalPort = 5187;
                context.Request.Scheme = "https";
                context.Request.Host = new Microsoft.AspNetCore.Http.HostString(new Uri(Receiver).Host);
                context.Request.Method = "HEAD";
                context.Request.Path = path;
            });
            var expected = path.EndsWith("/other", StringComparison.Ordinal) ? 404 : 204;
            Assert.Equal(expected, result.Response.StatusCode);
        }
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
