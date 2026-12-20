using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Sankrav.Identity.Contracts;

namespace MessageBridge.Admin.Tests.Identity;

public sealed class InvitationDeliveryTests
{
    private const string Email = "ravi@sankrav.test";
    private const string Endpoint = "/v1/team/invitations";
    private const string Issue = "OperatorAccess:IssuanceEnabled";
    private const string Redeem = "OperatorAccess:RedemptionEnabled";
    private readonly CatalogSettings _settings = new() { Sender = new() { Mode = Infrastructure.Providers.WhatsAppMode.Simulated } };
    private readonly EphemeralDataProtectionProvider _keys = new();
    private readonly Clock _clock = new();
    private readonly IConfiguration _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["OperatorIdentity:Issuer"] = FederatedTestProtocol.Issuer,
        ["OperatorIdentity:Product"] = FederatedTestProtocol.Product,
        ["OperatorIdentity:ClientId"] = FederatedTestProtocol.Client,
        ["OperatorIdentity:PublicOrigin"] = FederatedTestProtocol.Origin,
        ["OperatorAccess:LocalInbox"] = "true",
        [Issue] = "true",
        [Redeem] = "true"
    }).Build();

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private async Task WithQueueAsync(Func<MessageBridgeDbContext, InvitationService, OperatorSession, Task> check)
    {
        await using var host = new AdminHost { ReportClock = _clock };
        await host.SeedOperatorsAsync();
        await host.UpdateAsync(async db =>
        {
            var admin = await db.Set<OperatorAccount>().SingleAsync(a => a.Login == "alpha");
            var session = new OperatorSession { Account = admin, AccessVersion = admin.AccessVersion };
            var service = new InvitationService(db, _settings, _config, _clock, _keys);
            var command = new TeamCommand(Guid.NewGuid(), "create", null, 0, "ravi", "Draft templates") { Email = Email };
            var result = await service.ChangeAsync(session, command, default);
            Assert.Equal("Queued", result.Delivery);
            Assert.DoesNotContain(Email, command.ToString());
            Assert.DoesNotContain(Email, JsonSerializer.Serialize(result));
            await check(db, service, session);
        });
    }

    private static Task<OperatorInvitation> InvitationAsync(MessageBridgeDbContext db) =>
        db.Set<OperatorInvitation>().AsNoTracking().SingleAsync();

    private static void Clean(OperatorInvitation row, string state, string delivery)
    {
        Assert.Equal(state, row.State);
        Assert.Equal(delivery, row.Delivery);
        Assert.Null(row.ProtectedMail);
        Assert.Null(row.MailDue);
    }

    [Fact]
    public Task RegistrationOnlyDisclosesEmailToIdentityAndSubsequentPollClearsSensitiveData() =>
        WithQueueAsync(async (db, service, session) =>
        {
            var client = new TestInvitationClient(_clock);
            var queued = await InvitationAsync(db);
            Assert.NotNull(queued.ProtectedMail);
            Assert.DoesNotContain(Email, queued.ProtectedMail);
            Assert.Null(queued.ChallengeId);
            Assert.True(await InvitationMailWorker.ProcessAsync(service, client, _settings, default));
            var sent = await InvitationAsync(db);
            Clean(sent, "Open", "Queued");
            Assert.NotNull(client.Last);
            Assert.Equal(Email, client.Last.Email);
            Assert.Equal(queued.Id, client.Last.Offer.InvitationId);
            Assert.Equal(_settings.Scope, client.Last.Offer.Workspace);
            Assert.Equal("join", client.Last.ReturnKey);
            Assert.Equal(queued.Expires, client.Last.Expires);
            Assert.Equal(TestInvitationClient.Mask, sent.MaskedEmail);
            Assert.NotNull(sent.ChallengeId);
            Assert.NotNull(sent.SyncDue);
            _clock.Now = sent.SyncDue.Value;
            Assert.True(await InvitationMailWorker.ProcessAsync(service, client, _settings, default));
            var delivered = await InvitationAsync(db);
            Clean(delivered, "Open", "Submitted");
            Assert.Null(delivered.SyncDue);
            Assert.Null(await service.ClaimMailAsync(default));
            var command = new TeamCommand(Guid.NewGuid(), "revoke", queued.Id, queued.Version, null, "Recipient changed");
            await service.ChangeAsync(session, command, default);
            var cancel = await service.ClaimMailAsync(default);
            Assert.NotNull(cancel);
            Assert.True(cancel.Cancel);
            Assert.Null(cancel.Email);
            Assert.Equal(sent.ChallengeId, cancel.ChallengeId);
            _clock.Now = _clock.Now.AddMinutes(2);
            Assert.True(await InvitationMailWorker.ProcessAsync(service, client, _settings, default));
            var final = await InvitationAsync(db);
            Assert.Null(final.SyncDue);
            Assert.Equal("Revoked", final.State);
            Assert.DoesNotContain(Email, JsonSerializer.Serialize(await db.Set<AccessEvent>().ToListAsync()));
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task RegistrationOutageRetriesSameEncryptedOfferAndEventuallyErasesAddress(bool recovered) =>
        WithQueueAsync(async (db, service, _) =>
        {
            var client = new TestInvitationClient(_clock) { Offline = true };
            var queued = await InvitationAsync(db);
            Assert.NotNull(queued.ProtectedMail);
            int[] delays = [10, 20, 40, 80, 160, 300, 300];
            for (var i = 0; i < delays.Length; i++)
            {
                Assert.False(await InvitationMailWorker.ProcessAsync(service, client, _settings, default));
                var retry = await InvitationAsync(db);
                Assert.Equal(i + 1, retry.MailAttempts);
                Assert.Equal("Queued", retry.Delivery);
                Assert.Equal(queued.ProtectedMail, retry.ProtectedMail);
                Assert.Equal(_clock.Now.AddSeconds(delays[i]), retry.MailDue);
                _clock.Now = retry.MailDue!.Value.AddTicks(-1);
                Assert.Null(await service.ClaimMailAsync(default));
                _clock.Now = _clock.Now.AddTicks(1);
            }
            if (!recovered)
            {
                _clock.Now = queued.Expires;
            }
            client.Offline = !recovered;
            await InvitationMailWorker.ProcessAsync(service, client, _settings, default);
            var final = await InvitationAsync(db);
            Assert.Equal(delays.Length + (recovered ? 1 : 0), client.RegistrationAttempts);
            Clean(final, recovered ? "Open" : "Expired", recovered ? "Queued" : "Cancelled");
            Assert.Equal(recovered, final.ChallengeId.HasValue);
            if (recovered)
            {
                Assert.Equal(queued.Id, client.Last?.Offer.InvitationId);
                Assert.Equal(queued.Expires, client.Last?.Expires);
            }
            Assert.DoesNotContain(Email, JsonSerializer.Serialize(await db.Set<AccessEvent>().ToListAsync()));
        });

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    public Task IdentityRetryAfterDelaysRegistrationUntilServerDeadline(int status) =>
        WithQueueAsync(async (db, service, _) =>
        {
            var client = new TestInvitationClient(_clock) { Offline = true, FailureStatus = status, RetryAfterSeconds = 137 };
            var queued = await InvitationAsync(db);
            Assert.False(await InvitationMailWorker.ProcessAsync(service, client, _settings, default));
            var retry = await InvitationAsync(db);
            Assert.Equal(_clock.Now.AddSeconds(137), retry.MailDue);
            Assert.Equal(queued.ProtectedMail, retry.ProtectedMail);
            client.Offline = false;
            _clock.Now = retry.MailDue!.Value.AddTicks(-1);
            Assert.False(await InvitationMailWorker.ProcessAsync(service, client, _settings, default));
            Assert.Equal(1, client.RegistrationAttempts);
            _clock.Now = _clock.Now.AddTicks(1);
            Assert.True(await InvitationMailWorker.ProcessAsync(service, client, _settings, default));
            Assert.Equal(2, client.RegistrationAttempts);
            Clean(await InvitationAsync(db), "Open", "Queued");
        });

    [Fact]
    public Task LostRegistrationReplyThenRevokeRetriesCancellationByOriginalOfferUntilAcknowledged() =>
        WithQueueAsync(async (db, service, session) =>
        {
            var client = new TestInvitationClient(_clock) { LoseRegistrationReply = true };
            Assert.False(await InvitationMailWorker.ProcessAsync(service, client, _settings, default));
            var unknown = await InvitationAsync(db);
            var offer = Assert.IsType<RegisterInvitation>(client.Last).Offer;
            Assert.Equal(unknown.Id, offer.InvitationId);
            Assert.Equal(unknown.Version, offer.Version);
            Assert.Null(unknown.ChallengeId);
            Assert.NotNull(unknown.ProtectedMail);

            var command = new TeamCommand(Guid.NewGuid(), "revoke", unknown.Id, unknown.Version, null, "Recipient changed");
            await service.ChangeAsync(session, command, default);
            var revoked = await InvitationAsync(db);
            Clean(revoked, "Revoked", "Cancelled");
            Assert.Null(revoked.ChallengeId);
            Assert.Equal(_clock.Now, revoked.SyncDue);

            _config[Issue] = "false";
            client.Offline = true;
            Assert.False(await InvitationMailWorker.ProcessAsync(service, client, _settings, default));
            Assert.Equal(offer, Assert.Single(client.OfferCancellations));
            Assert.False(client.WasCancelled(offer));
            var retry = await InvitationAsync(db);
            Clean(retry, "Revoked", "Cancelled");
            Assert.Null(retry.ChallengeId);
            Assert.Equal(_clock.Now.AddSeconds(20), retry.SyncDue);
            _clock.Now = retry.SyncDue!.Value.AddTicks(-1);
            Assert.Null(await service.ClaimMailAsync(default));

            client.Offline = false;
            _clock.Now = _clock.Now.AddTicks(1);
            Assert.True(await InvitationMailWorker.ProcessAsync(service, client, _settings, default));
            Assert.True(client.WasCancelled(offer));
            Assert.Equal(new[] { offer, offer }, client.OfferCancellations);
            Assert.Equal(1, client.RegistrationAttempts);
            var final = await InvitationAsync(db);
            Clean(final, "Revoked", "Cancelled");
            Assert.Null(final.SyncDue);
            _clock.Now = _clock.Now.AddHours(1);
            Assert.Null(await service.ClaimMailAsync(default));
            Assert.DoesNotContain(Email, JsonSerializer.Serialize(await db.Set<AccessEvent>().ToListAsync()));
        });

    [Fact]
    public Task RevocationDuringFirstLeaseCancelsByOfferAndNeverRevealsTheRegistrationAddress() =>
        WithQueueAsync(async (db, service, session) =>
        {
            var leased = await service.ClaimMailAsync(default);
            Assert.NotNull(leased);
            var command = new TeamCommand(Guid.NewGuid(), "revoke", leased.Id, 1, null, "Withdraw invitation");
            await service.ChangeAsync(session, command, default);

            var client = new TestInvitationClient(_clock);
            Assert.True(await InvitationMailWorker.ProcessAsync(service, client, _settings, default));
            var offer = Assert.Single(client.OfferCancellations);
            Assert.Equal(new InvitationReference(leased.Id, 1, _settings.Scope), offer);
            Assert.True(client.WasCancelled(offer));
            Assert.Equal(0, client.RegistrationAttempts);

            await service.CompleteMailAsync(leased, null, null, null, default);
            var final = await InvitationAsync(db);
            Clean(final, "Revoked", "Cancelled");
            Assert.Null(final.ChallengeId);
            Assert.Null(final.SyncDue);
            Assert.Null(await service.ClaimMailAsync(default));
        });

    [Fact]
    public Task LeaseExpiryRetriesTheSameOfferAndLateResultsCannotOverwriteTheCurrentClaim() =>
        WithQueueAsync(async (db, service, _) =>
        {
            var original = await service.ClaimMailAsync(default);
            Assert.NotNull(original);
            Assert.Equal(Email, original.Email);
            Assert.Equal(nameof(InvitationMail), original.ToString());
            Assert.Null(await service.ClaimMailAsync(default));
            _clock.Now = _clock.Now.AddMinutes(2);
            var second = await service.ClaimMailAsync(default);
            Assert.NotNull(second);
            Assert.Equal(original.Id, second.Id);
            Assert.Equal(original.Email, second.Email);
            Assert.Equal(2, second.Attempt);
            await service.CompleteMailAsync(original, Guid.NewGuid(), "Submitted", TestInvitationClient.Mask, default);
            Assert.Null((await InvitationAsync(db)).ChallengeId);
            var challenge = Guid.NewGuid();
            await service.CompleteMailAsync(second, challenge, "Submitted", TestInvitationClient.Mask, default);
            await service.CompleteMailAsync(original, null, "Failed", null, default);
            var row = await InvitationAsync(db);
            Assert.Equal(challenge, row.ChallengeId);
            Clean(row, "Open", "Submitted");
            Assert.Single(await db.Set<AccessEvent>().Where(x => x.Actor == "system").ToListAsync());
        });

    [Fact]
    public Task MissingKeyMarksDeliveryFailedWithoutReturningOrLoggingProtectedData() =>
        WithQueueAsync(async (db, service, _) =>
        {
            var wrongKeys = new InvitationService(db, _settings, _config, _clock, new EphemeralDataProtectionProvider());
            Assert.Null(await wrongKeys.ClaimMailAsync(default));
            Clean(await InvitationAsync(db), "Open", "Failed");
            Assert.Null(await service.ClaimMailAsync(default));
            Assert.DoesNotContain(Email, JsonSerializer.Serialize(await db.Set<AccessEvent>().ToListAsync()));
        });

    [Theory]
    [InlineData("disabled")]
    [InlineData("version")]
    [InlineData("disconnected")]
    [InlineData("suspended")]
    [InlineData("expired")]
    public Task DispatchRechecksIssuerAndExpiryBeforeDisclosingTheAddress(string reason) =>
        WithQueueAsync(async (db, service, session) =>
        {
            var admin = await db.Set<OperatorAccount>().SingleAsync(a => a.Id == session.Account.Id);
            switch (reason)
            {
                case "disabled":
                    admin.Enabled = false;
                    break;
                case "version":
                    admin.AccessVersion++;
                    break;
                case "disconnected":
                    (await db.Set<OperatorIdentityLink>().SingleAsync(l => l.AccountId == admin.Id)).State = "disconnected";
                    break;
                case "suspended":
                    var subject = FederatedTestProtocol.Subject(admin.Login);
                    (await db.Set<IdentityProductSubject>().SingleAsync(s => s.Subject == subject)).State = "suspended";
                    break;
                case "expired":
                    _clock.Now = (await InvitationAsync(db)).Expires;
                    break;
            }
            await db.SaveChangesAsync();
            Assert.Null(await service.ClaimMailAsync(default));
            var final = await InvitationAsync(db);
            Clean(final, reason == "expired" ? "Expired" : "Revoked", "Cancelled");
            Assert.Null(final.ChallengeId);
            Assert.Equal(0, final.MailAttempts);
        });

    [Fact]
    public Task PausingIssuanceAndRedemptionAreIndependentControls() =>
        WithQueueAsync(async (db, service, _) =>
        {
            _config[Issue] = "false";
            Assert.Null(await service.ClaimMailAsync(default));
            Assert.Equal(0, (await InvitationAsync(db)).MailAttempts);
            _config[Issue] = "true";
            var client = new TestInvitationClient(_clock);
            Assert.True(await InvitationMailWorker.ProcessAsync(service, client, _settings, default));
            var row = await InvitationAsync(db);
            var intent = new InvitationIntent(row.Id, row.Version, row.ChallengeId!.Value);
            _config[Issue] = "false";
            Assert.True(await service.CanStartAsync(intent, default));
            _config[Redeem] = "false";
            Assert.Equal(503, (await Assert.ThrowsAsync<CatalogError>(() => service.CanStartAsync(intent, default))).Status);
            _config[Redeem] = "true";
            _clock.Now = row.Expires;
            Assert.False(await service.CanStartAsync(intent, default));
        });

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("ravi@external.test")]
    [InlineData("ravi..test@sankrav.test")]
    [InlineData("ravi@sankrav.test\r\nBcc:dev@sankrav.test")]
    [InlineData("ravi@sankrav.test,dev@sankrav.test")]
    [InlineData(".ravi@sankrav.test")]
    [InlineData("ravi.@sankrav.test")]
    [InlineData("Name <ravi@sankrav.test>")]
    public async Task InvalidEmailOrHeaderInjectionNeverQueuesAnInvitation(string? email)
    {
        await using var host = new AdminHost();
        await host.SeedOperatorsAsync();
        using var admin = host.Browser();
        await AdminHost.SignInAsync(admin, "alpha");
        using var result = await admin.PostAsJsonAsync(Endpoint, new { alias = "ravi", reason = "Shared work", email });
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        await host.UpdateAsync(async db => Assert.Empty(await db.Set<OperatorInvitation>().ToListAsync()));
    }

    [Theory]
    [InlineData("revoke")]
    [InlineData("replace")]
    [InlineData("expire")]
    public Task LateRegistrationQueuesRemoteCancellationAndNeverReopensTheOffer(string action) =>
        WithQueueAsync(async (db, service, session) =>
        {
            var claimed = await service.ClaimMailAsync(default);
            Assert.NotNull(claimed);
            if (action == "expire")
            {
                _clock.Now = claimed.Expires;
                await service.ExpireAsync(_clock.Now, default);
                await db.SaveChangesAsync();
            }
            else
            {
                var command = new TeamCommand(Guid.NewGuid(), action, claimed.Id, 1, null, "Security review")
                {
                    Email = action == "replace" ? "dev@sankrav.test" : null
                };
                await service.ChangeAsync(session, command, default);
            }
            var challenge = Guid.NewGuid();
            await service.CompleteMailAsync(claimed, challenge, "Submitted", TestInvitationClient.Mask, default);
            var previous = await db.Set<OperatorInvitation>().AsNoTracking().SingleAsync(i => i.Id == claimed.Id);
            var state = action switch { "revoke" => "Revoked", "replace" => "Replaced", _ => "Expired" };
            Clean(previous, state, "Cancelled");
            Assert.Equal(challenge, previous.ChallengeId);
            Assert.Equal(action != "expire", previous.SyncDue != null);
            Assert.False(await service.CanStartAsync(new InvitationIntent(claimed.Id, 1, challenge), default));
            if (action == "replace")
            {
                var replacement = await service.ClaimMailAsync(default);
                Assert.NotNull(replacement);
                Assert.NotEqual(claimed.Id, replacement.Id);
                Assert.Equal("dev@sankrav.test", replacement.Email);
            }
        });
}
