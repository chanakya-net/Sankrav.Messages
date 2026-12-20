using MessageBridge.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace MessageBridge.Admin.Tests;

internal sealed class TestMailbox : IInvitationMailer
{
    public bool Configured { get; set; } = true;
    public bool Fail { get; set; }
    private readonly List<(string Email, string Link)> _sent = [];
    public Task SendAsync(string email, string link, DateTimeOffset expires, CancellationToken ct)
    {
        if (Fail)
        {
            throw new InvalidOperationException("Synthetic SMTP failure");
        }
        _sent.Add((email, link));
        return Task.CompletedTask;
    }

    internal static async Task<(string Email, string Link)> DeliverAsync(AdminHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<InvitationService>();
        var mailbox = (TestMailbox)scope.ServiceProvider.GetRequiredService<IInvitationMailer>();
        Assert.True(await InvitationMailWorker.ProcessAsync(service, mailbox, default));
        return mailbox._sent.Last();
    }
}
