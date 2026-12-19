using Microsoft.Extensions.Configuration;
using Npgsql;
using Shouldly;

namespace MessageBridge.Worker.Tests;

public sealed class ReconcileTests
{
    [Fact]
    public void Rebuild_has_an_independent_bounded_timeout()
    {
        using var config = new ConfigurationManager();
        Reconcile.TimeoutFor(config, true).ShouldBe(TimeSpan.FromMinutes(30));
        config["Delivery:RebuildTimeoutMinutes"] = "90";
        Reconcile.TimeoutFor(config, true).ShouldBe(TimeSpan.FromMinutes(90));
        Reconcile.TimeoutFor(config, false).ShouldBe(TimeSpan.FromMinutes(1));
        config["Delivery:RebuildTimeoutMinutes"] = "0";
        Should.Throw<InvalidOperationException>(() => Reconcile.TimeoutFor(config, true));
    }

    [Fact]
    public void Report_distinguishes_rebuild_preview_from_commit_and_normal_work()
    {
        Reconcile.Summary(true, 10, 2).ShouldBe("Shadow comparison. Checked 10 dispatches, 2 corrections.");
        Reconcile.Summary(false, 10, 0).ShouldBe("Rebuilt. Checked 10 dispatches, 0 corrections.");
        Reconcile.Summary(true, 3).ShouldContain("Dry run rolled back");
        Reconcile.Summary(false, 3).ShouldContain("Reconciliation batch committed");
    }

    [Fact]
    public async Task Dry_run_with_an_unavailable_store_fails_instead_of_claiming_success()
    {
        using var config = new ConfigurationManager
        {
            ["Database:Host"] = "127.0.0.1",
            ["Database:Port"] = "1",
            ["Database:Username"] = "fixture",
            ["Database:Database"] = "fixture",
            ["Database:Password"] = "synthetic"
        };
        await Should.ThrowAsync<NpgsqlException>(() => Reconcile.RunAsync(config, true));
        await Should.ThrowAsync<NpgsqlException>(() => Reconcile.RunAsync(config, true, rebuild: true));
        var failure = await Should.ThrowAsync<InvalidOperationException>(() => Reconcile.RunAsync(config, true, Guid.NewGuid()));
        failure.GetBaseException().ShouldBeOfType<System.Net.Sockets.SocketException>();
    }
}
