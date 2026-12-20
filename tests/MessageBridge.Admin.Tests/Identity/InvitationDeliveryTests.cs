using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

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
        ["OperatorAccess:Mail:Security"] = "Mailpit",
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SmtpOutageUsesBoundedBackoffAndClearsThePayloadAfterLastAttempt(bool recovered) =>
        WithQueueAsync(async (db, service, _) =>
        {
            var mailbox = new TestMailbox { Fail = true };
            var queued = await InvitationAsync(db);
            Assert.NotNull(queued.ProtectedMail);
            Assert.DoesNotContain(Email, queued.ProtectedMail);
            for (var seconds = 15; seconds <= 30; seconds += 15)
            {
                Assert.False(await InvitationMailWorker.ProcessAsync(service, mailbox, default));
                var retry = await InvitationAsync(db);
                Assert.Equal(queued.ProtectedMail, retry.ProtectedMail);
                Assert.Equal(_clock.Now.AddSeconds(seconds), retry.MailDue);
                _clock.Now = retry.MailDue!.Value.AddTicks(-1);
                Assert.Null(await service.ClaimMailAsync(default));
                _clock.Now = _clock.Now.AddTicks(1);
            }
            mailbox.Fail = !recovered;
            Assert.Equal(recovered, await InvitationMailWorker.ProcessAsync(service, mailbox, default));
            var final = await InvitationAsync(db);
            Assert.Equal(3, final.MailAttempts);
            Clean(final, "Open", recovered ? "Submitted" : "Failed");
            Assert.Null(await service.ClaimMailAsync(default));
            var audit = await db.Set<AccessEvent>().SingleAsync(e => e.Actor == "system");
            Assert.Equal(final.Delivery, audit.State);
            Assert.DoesNotContain(Email, JsonSerializer.Serialize(audit));
        });

    [Fact]
    public Task LeaseExpiryRetriesTheSameLinkAndLateResultsCannotOverwriteTheCurrentClaim() =>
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
            Assert.Equal(original.Link, second.Link);
            Assert.Equal(2, second.Attempt);
            await service.CompleteMailAsync(original, true, default);
            Assert.Equal("Queued", (await InvitationAsync(db)).Delivery);
            await service.CompleteMailAsync(second, true, default);
            await service.CompleteMailAsync(second, false, default);
            Clean(await InvitationAsync(db), "Open", "Submitted");
            Assert.Single(await db.Set<AccessEvent>().Where(x => x.Actor == "system").ToListAsync());
        });

    [Fact]
    public Task InterruptedWorkersCannotHoldAnUndeliveredLinkForever() =>
        WithQueueAsync(async (db, service, _) =>
        {
            for (var i = 1; i <= 3; i++)
            {
                Assert.Equal(i, (await service.ClaimMailAsync(default))?.Attempt);
                _clock.Now = _clock.Now.AddMinutes(2);
            }
            Assert.Null(await service.ClaimMailAsync(default));
            Clean(await InvitationAsync(db), "Open", "Failed");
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
    public Task DispatchRechecksIssuerAndExpiryBeforeDisclosingTheLink(string reason) =>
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
            Assert.Null(final.Verifier);
            Assert.Equal(0, final.MailAttempts);
        });

    [Fact]
    public Task ExpiryCleanupAlsoRemovesStaleAttemptCountersAndCancelsLeasedMail() =>
        WithQueueAsync(async (db, service, _) =>
        {
            var mail = await service.ClaimMailAsync(default);
            Assert.NotNull(mail);
            Assert.Null(await service.VerifyAsync("invalid", "source", default));
            Assert.Single(await db.Set<InvitationFailure>().ToListAsync());
            _clock.Now = mail.Expires;
            await service.ExpireAsync(_clock.Now, default);
            await db.SaveChangesAsync();
            await service.CompleteMailAsync(mail, true, default);
            var row = await InvitationAsync(db);
            Clean(row, "Expired", "Cancelled");
            Assert.Null(row.Verifier);
            Assert.Empty(await db.Set<InvitationFailure>().ToListAsync());
        });

    [Fact]
    public Task PausingIssuancePreservesQueuedMailAndRedemptionPauseIndependentlyStopsVerificationAndResume() =>
        WithQueueAsync(async (db, service, _) =>
        {
            _config[Issue] = "false";
            Assert.Null(await service.ClaimMailAsync(default));
            Assert.Equal(0, (await InvitationAsync(db)).MailAttempts);
            _config[Issue] = "true";
            var mail = await service.ClaimMailAsync(default);
            Assert.NotNull(mail);
            var credential = mail.Link.Split('#')[1];
            await service.CompleteMailAsync(mail, true, default);
            _config[Issue] = "false";
            var intent = await service.VerifyAsync(credential, "source", default);
            Assert.NotNull(intent);
            _config[Redeem] = "false";
            Assert.Equal(503, (await Assert.ThrowsAsync<CatalogError>(() => service.VerifyAsync(credential, "source", default))).Status);
            Assert.Equal(503, (await Assert.ThrowsAsync<CatalogError>(() => service.ResumeAsync(intent, default))).Status);
            _config[Redeem] = "true";
            Assert.Equal(intent, await service.ResumeAsync(intent, default));
        });

    [Fact]
    public Task LegacyTwelveCharacterCodeAndMailAreNotInterchangeable() =>
        WithQueueAsync(async (db, service, _) =>
        {
            var mail = await service.ClaimMailAsync(default);
            Assert.NotNull(mail);
            var credential = mail.Link.Split('#')[1];
            const string code = "ABCD2345EFGH";
            var old = credential[..^4] + code;
            Assert.Null(await service.VerifyAsync(old, "source", default));
            var row = await db.Set<OperatorInvitation>().SingleAsync();
            using var buffer = new MemoryStream();
            using var writer = new BinaryWriter(buffer, Encoding.UTF8);
            writer.Write("Messaging.Invitation.v1");
            writer.Write(row.Scope);
            writer.Write(row.Id.ToByteArray());
            writer.Write(credential.Split('.')[1]);
            writer.Write(code);
            row.Verifier = SHA256.HashData(buffer.ToArray());
            row.Delivery = null;
            row.ProtectedMail = null;
            row.MailDue = null;
            await db.SaveChangesAsync();
            Assert.Null(await service.VerifyAsync(credential, "source", default));
            Assert.Equal(new InvitationIntent(row.Id, row.Version), await service.VerifyAsync(old, "source", default));
            Assert.Null(await service.ClaimMailAsync(default));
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
    public Task LateSmtpSuccessCannotRestoreRevokedOrReplacedLinks(string action) =>
        WithQueueAsync(async (db, service, session) =>
        {
            var claimed = await service.ClaimMailAsync(default);
            Assert.NotNull(claimed);
            var command = new TeamCommand(Guid.NewGuid(), action, claimed.Id, 1, null, "Security review")
            {
                Email = action == "replace" ? "dev@sankrav.test" : null
            };
            await service.ChangeAsync(session, command, default);
            await service.CompleteMailAsync(claimed, true, default);
            var previous = await db.Set<OperatorInvitation>().AsNoTracking().SingleAsync(i => i.Id == claimed.Id);
            Clean(previous, action == "revoke" ? "Revoked" : "Replaced", "Cancelled");
            Assert.Null(await service.VerifyAsync(claimed.Link.Split('#')[1], "source", default));
            var replacement = await service.ClaimMailAsync(default);
            if (action == "replace")
            {
                Assert.NotNull(replacement);
                Assert.NotEqual(claimed.Link, replacement.Link);
                Assert.Equal(command.Email, replacement.Email);
            }
            else
            {
                Assert.Null(replacement);
            }
        });

    [Fact]
    public async Task DuplicateInvitationHeadersFailBeforeAnyAttemptAndNeverEchoInput()
    {
        await using var host = new AdminHost();
        await host.SeedOperatorsAsync();
        using var browser = host.Browser(false);
        await AdminHost.TokenAsync(browser, "/auth/start");
        using var start = new HttpRequestMessage(HttpMethod.Post, "/auth/identity/start");
        start.Headers.Add("Origin", FederatedTestProtocol.Origin);
        start.Headers.Add("X-Messaging-Invitation", ["private-marker-first", "private-marker-second"]);
        start.Content = JsonContent.Create(new { tabDigest = new string('a', 43), forceFresh = true, returnPage = "/join" });
        using var result = await browser.SendAsync(start);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.DoesNotContain("private-marker", await result.Content.ReadAsStringAsync());
        await host.UpdateAsync(async db =>
        {
            Assert.Empty(await db.Set<IdentityAttempt>().ToListAsync());
            Assert.Empty(await db.Set<InvitationFailure>().ToListAsync());
        });
    }

    [Fact]
    public async Task MissingMailConfigurationRejectsIssuanceBeforeAnyPersistence()
    {
        await using var host = new AdminHost();
        await host.SeedOperatorsAsync();
        using var admin = host.Browser();
        await AdminHost.SignInAsync(admin, "alpha");
        Assert.IsType<TestMailbox>(host.Services.GetRequiredService<IInvitationMailer>()).Configured = false;
        using var result = await admin.PostAsJsonAsync(Endpoint, new { alias = "ravi", reason = "Shared work", email = Email });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, result.StatusCode);
        await host.UpdateAsync(async db => Assert.Empty(await db.Set<OperatorInvitation>().ToListAsync()));
    }
}
