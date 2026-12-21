using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class LocalBootstrapTests
{
    [Fact]
    public async Task Restart_keeps_disabled_federated_accounts_and_never_creates_a_password()
    {
        await using var host = new AdminHost();
        await host.SeedOperatorsAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var config = services.GetRequiredService<IConfiguration>();
        var path = Directory.CreateDirectory(config["Admin:KeyDirectory"]!).FullName;
        config["Admin:LocalDirectory"] = path;
        var access = services.GetRequiredService<ProductBootstrap>();
        var db = services.GetRequiredService<MessageBridgeDbContext>();
        var settings = services.GetRequiredService<CatalogSettings>();
        await services.GetRequiredService<IdentityProvisioning>().RunAsync(
            ["identity-disable", "alpha", settings.Scope, "deployment-owner", "Synthetic disable"], TextWriter.Null, default);
        await access.ProvisionAsync(["local-bootstrap"]);
        await access.ProvisionAsync(["local-bootstrap"]);
        db.ChangeTracker.Clear();

        var original = await db.Set<OperatorAccount>().SingleAsync(a => a.Login == "alpha");
        original.Enabled.ShouldBeFalse();
        original.PasswordHash.ShouldBeNull();
        (await db.Set<OperatorAccount>().CountAsync()).ShouldBe(3);
        File.Exists(Path.Combine(path, "initial-password")).ShouldBeFalse();
        (await db.Set<Revision>().CountAsync()).ShouldBe(CatalogFixtures.Examples().Count());
    }

    [Fact]
    public async Task Bootstrap_rejects_nonlocal_environments_before_creating_an_operator()
    {
        await using var host = new AdminHost();
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<CatalogSettings>().Environment = "other";
        var access = services.GetRequiredService<ProductBootstrap>();
        await Should.ThrowAsync<InvalidOperationException>(() => access.ProvisionAsync(["local-bootstrap"]));
        (await services.GetRequiredService<MessageBridgeDbContext>().Set<OperatorAccount>().AnyAsync()).ShouldBeFalse();
    }
}
