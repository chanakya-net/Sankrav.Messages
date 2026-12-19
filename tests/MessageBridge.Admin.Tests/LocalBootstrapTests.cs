using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace MessageBridge.Admin.Tests;

public sealed class LocalBootstrapTests
{
    [Fact]
    public async Task Restart_keeps_the_original_account_and_does_not_reenable_it()
    {
        await using var host = new AdminHost();
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var config = services.GetRequiredService<IConfiguration>();
        var path = Directory.CreateDirectory(config["Admin:KeyDirectory"]!).FullName;
        config["Admin:LocalDirectory"] = path;
        var access = services.GetRequiredService<OperatorAccess>();
        var db = services.GetRequiredService<MessageBridgeDbContext>();
        await access.ProvisionAsync(["local-bootstrap"], TextReader.Null);
        var passwordFile = Path.Combine(path, "initial-password");
        var password = await File.ReadAllTextAsync(passwordFile);
        password.Trim().Length.ShouldBe(48);
        var account = await db.Set<OperatorAccount>().SingleAsync();
        account.Login.ShouldBe("local-admin");
        var hash = account.PasswordHash;
        await access.ProvisionAsync(["disable", account.Login], TextReader.Null);
        await access.ProvisionAsync(["local-bootstrap"], TextReader.Null);

        db.ChangeTracker.Clear();
        var original = await db.Set<OperatorAccount>().SingleAsync();
        original.Enabled.ShouldBeFalse();
        original.PasswordHash.ShouldBe(hash);
        (await File.ReadAllTextAsync(passwordFile)).ShouldBe(password);
        (await db.Set<Revision>().CountAsync()).ShouldBe(CatalogFixtures.Examples().Count());
    }

    [Fact]
    public async Task Bootstrap_rejects_nonlocal_environments_before_creating_an_operator()
    {
        await using var host = new AdminHost();
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<CatalogSettings>().Environment = "other";
        var access = services.GetRequiredService<OperatorAccess>();
        await Should.ThrowAsync<CatalogError>(() => access.ProvisionAsync(["local-bootstrap"], TextReader.Null));
        (await services.GetRequiredService<MessageBridgeDbContext>().Set<OperatorAccount>().AnyAsync()).ShouldBeFalse();
    }
}
