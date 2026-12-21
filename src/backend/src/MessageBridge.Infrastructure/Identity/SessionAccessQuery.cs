using System.Runtime.CompilerServices;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace MessageBridge.Infrastructure.Identity;

// Cache the query plan per EF model. Every request reads permissions and continuity in the same database snapshot.
internal static class SessionAccessQuery
{
    private static readonly ConditionalWeakTable<IModel, Plan> Plans = [];

    internal static Func<MessageBridgeDbContext, Guid, DateTimeOffset, DateTimeOffset, string, string, string, string,
        CancellationToken, Task<OperatorSessionAccess?>> For(MessageBridgeDbContext db) =>
        Plans.GetValue(db.Model, static _ => new Plan()).Execute;

    private sealed class Plan
    {
        internal readonly Func<MessageBridgeDbContext, Guid, DateTimeOffset, DateTimeOffset, string, string, string, string,
            CancellationToken, Task<OperatorSessionAccess?>> Execute = EF.CompileAsyncQuery(
            (MessageBridgeDbContext db, Guid id, DateTimeOffset now, DateTimeOffset idleThreshold,
                string scope, string issuer, string product, string client, CancellationToken ct) =>
                db.Set<OperatorSession>().AsNoTracking().Include(s => s.Account)
                    .Where(s => s.Id == id && s.Account.Scope == scope && s.Account.Enabled
                        && (s.Account.Role == "Admin" || s.Account.Role == "TemplateManager")
                        && s.AccessVersion > 0 && s.Account.AccessVersion == s.AccessVersion
                        && s.Account.Generation == s.LinkGeneration && !s.Revoked
                        && s.Issuer == issuer && s.Product == product && s.ClientId == client
                        && s.ProviderSubject != null && s.ProviderSid != null && s.SecurityRevision > 0
                        && s.Expires > now && s.LastSeen > idleThreshold && s.ProviderExpires > now
                        && db.Set<OperatorIdentityLink>().Any(l => l.Id == s.IdentityLinkId && l.Scope == scope
                            && l.Issuer == issuer && l.Product == product && l.Subject == s.ProviderSubject
                            && l.AccountId == s.Account.Id && l.Generation == s.LinkGeneration && l.State == "active"
                            && l.LinkedAt != null && l.ProtectedAt != null)
                        && !db.Set<IdentityProductSubject>().Any(a => a.Scope == scope && a.Issuer == issuer
                            && a.Product == product && a.Subject == s.ProviderSubject
                            && (a.State != "active" || a.RevisionFloor > s.SecurityRevision || a.LogoutFloor >= s.AuthTime))
                        && !db.Set<IdentityStream>().Any(st => st.Scope == scope && st.Issuer == issuer
                            && st.Product == product && st.Quarantined)
                        && !db.Set<IdentitySessionTombstone>().Any(t => t.Scope == scope && t.Issuer == issuer
                            && t.Product == product && t.Sid == s.ProviderSid && (t.SubjectKey == "" || t.SubjectKey == s.ProviderSubject)))
                    .Select(s => new OperatorSessionAccess(s, issuer == "" || product == "" ||
                        !db.Set<IdentityStream>().Any(st => st.Scope == scope && st.Issuer == issuer
                            && st.Product == product && !st.Uncertain)))
                    .SingleOrDefault());
    }
}
