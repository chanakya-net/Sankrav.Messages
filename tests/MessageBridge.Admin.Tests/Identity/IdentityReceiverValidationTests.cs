using System.Text.Json;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Sankrav.Identity.Contracts;
using static MessageBridge.Admin.Tests.Identity.IdentityInboxTests;

namespace MessageBridge.Admin.Tests.Identity;

public sealed class IdentityReceiverValidationTests
{
    [Fact]
    public async Task MalformedOrForeignDeliveryDoesNotCommitAnyFacts()
    {
        await using var fixture = new ReconciliationFixture();
        var valid = Event(1, "ProfileChanged", new { profileVersion = 2 });
        foreach (var invalid in new[]
                 {
                     valid with { Id = "not-a-guid" },
                     valid with { Position = 0 },
                     valid with { PayloadVersion = 2 },
                     valid with { Payload = JsonSerializer.SerializeToElement(new { unexpected = 1 }) },
                     valid with { Payload = JsonSerializer.SerializeToElement(new { profileVersion = 0 }) },
                     valid with { Type = "Unknown" },
                     Event(1, "SessionRevoked", new { sid = "" })
                 })
        {
            Assert.False(await fixture.Inbox.CommitAsync(fixture.Delivery(invalid), default));
        }
        Assert.False(await fixture.Inbox.CommitAsync(fixture.Delivery(valid) with { Aud = "foreign" }, default));
        Assert.False(await fixture.Inbox.CommitAsync(fixture.Delivery(valid, valid), default));
        Assert.Empty(fixture.Db.Set<IdentityEventInbox>());
    }

    [Fact]
    public async Task ContactAndProfileFactsInvalidateCachedEvidenceWithoutLoweringVersions()
    {
        await using var fixture = new ReconciliationFixture();
        var session = await fixture.SeedSessionAsync();
        Assert.True(await fixture.Inbox.CommitAsync(
            fixture.Delivery(Event(1, "ContactChanged", new { contactVersion = 2 })), default));
        Assert.Null((await fixture.Db.Set<OperatorSession>().SingleAsync(s => s.Id == session.Id)).StatusVerifiedAt);
        Assert.True(await fixture.Inbox.CommitAsync(
            fixture.Delivery(Event(2, "VerificationWithdrawn", new { contactVersion = 1 })), default));
        Assert.True(await fixture.Inbox.CommitAsync(
            fixture.Delivery(Event(3, "ProfileChanged", new { profileVersion = 3 })), default));
        var subject = await fixture.Db.Set<IdentityProductSubject>().SingleAsync();
        Assert.Equal(2, subject.ContactVersion);
        Assert.Equal(3, subject.ProfileVersion);
        Assert.False(await fixture.Store.ApplyStatusAsync(session.Id, fixture.Status, fixture.Time.GetUtcNow(), default));
    }

    [Fact]
    public async Task SnapshotRepeatedSidRepairsTombstoneAndRevokesSession()
    {
        await using var fixture = new ReconciliationFixture();
        await fixture.SeedSessionAsync();
        var cycle = await fixture.Work.ClaimAsync(default);
        Assert.NotNull(cycle);
        var change = new Sankrav.Identity.Contracts.Change(1, ReconciliationFixture.Subject, 1, true, 1, ReconciliationFixture.Sid);
        await fixture.Work.ApplySnapshotAsync(cycle!, new Snapshot([change, change with { Position = 2 }]), default);
        Assert.Single(fixture.Db.Set<IdentitySessionTombstone>());
        Assert.True((await fixture.Db.Set<OperatorSession>().SingleAsync()).Revoked);
    }

    [Fact]
    public async Task OldLogoutAndTombstoneEvidenceExpiresButInboxPositionsAreRetained()
    {
        await using var fixture = new ReconciliationFixture();
        var now = fixture.Time.GetUtcNow();
        var session = await fixture.SeedSessionAsync();
        await fixture.Store.LogoutAsync(session.Id, now, default);
        Assert.True(await fixture.Inbox.CommitAsync(fixture.Delivery(Event(1, "ProfileChanged", new { profileVersion = 2 })), default));
        fixture.Db.Add(new IdentityLogoutInbox
        {
            Scope = fixture.Settings.Scope,
            Issuer = ReconciliationFixture.Issuer,
            ClientId = ReconciliationFixture.Client,
            Jti = "old-jti",
            Digest = "old-digest",
            Received = now
        });
        await fixture.Db.SaveChangesAsync();
        fixture.Time.Advance(TimeSpan.FromDays(38));
        await fixture.Work.ExpireAsync(default);
        Assert.Empty(fixture.Db.Set<IdentitySessionTombstone>());
        Assert.Empty(fixture.Db.Set<IdentityLogoutInbox>());
        Assert.Single(fixture.Db.Set<IdentityEventInbox>());
    }
}
