using System.Globalization;
using System.Security.Cryptography;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Identity;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Admin;

internal static class TeamApi
{
    internal sealed record Invite(string Alias, string Reason, string Email)
    {
        public override string ToString() => nameof(Invite);
    }
    internal sealed record Replace(long Version, string Reason, string Email)
    {
        public override string ToString() => nameof(Replace);
    }
    internal sealed record Transition(long Version, string Reason);
    private sealed class Row
    {
        public required string Kind { get; init; }
        public Guid Id { get; init; }
        public required string Alias { get; init; }
        public required string Role { get; init; }
        public required string State { get; init; }
        public string? Creator { get; init; }
        public DateTimeOffset? Created { get; init; }
        public DateTimeOffset? Changed { get; init; }
        public DateTimeOffset? Expires { get; init; }
        public string? MaskedEmail { get; init; }
        public string? Delivery { get; init; }
        public long Version { get; init; }
    }

    private const int PageSize = 25;

    internal static string? LocalInbox(IConfiguration config, CatalogSettings settings) =>
        settings.Simulation && settings.Environment == "local" && config.GetValue<bool>("OperatorAccess:LocalInbox")
            ? "http://127.0.0.1:8125" : null;

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/team", PageAsync);
        api.MapPost("/team/invitations", (HttpContext c, InvitationService service, Invite input) =>
            ExecuteAsync(c, service, new TeamCommand(Id(c), "create", null, 0, input.Alias, input.Reason) { Email = input.Email }));
        api.MapPost("/team/invitations/{id:guid}/replace", (Guid id, HttpContext c, InvitationService service, Replace input) =>
            ExecuteAsync(c, service, new TeamCommand(Id(c), "replace", id, input.Version, null, input.Reason) { Email = input.Email }));
        foreach (var action in new[] { "revoke", "disable", "restore" })
        {
            var kind = action == "revoke" ? "invitations" : "managers";
            api.MapPost($"/team/{kind}/{{id:guid}}/{action}", (Guid id, HttpContext c, InvitationService service, Transition input) =>
                ExecuteAsync(c, service, new TeamCommand(Id(c), action, id, input.Version, null, input.Reason)));
        }
    }

    private static Guid Id(HttpContext c) => Guid.ParseExact(c.Request.Headers["X-Operation-Id"].ToString(), "D");

    private static async Task<IResult> ExecuteAsync(HttpContext c, InvitationService service, TeamCommand command)
    {
        var config = c.RequestServices.GetRequiredService<IConfiguration>();
        if (command.Action is "create" or "replace"
            && string.IsNullOrWhiteSpace(config["OperatorIdentity:CredentialReferences:Invitations"]))
        {
            throw new CatalogError(503, "Identity invitations are not configured.");
        }
        var actor = (OperatorSession)c.Items[typeof(OperatorSession)]!;
        var result = await service.ChangeAsync(actor, command, c.RequestAborted);
        return Results.Json(result, statusCode: result.Created ? 201 : 200);
    }

    private static int Offset(string? cursor, IDataProtector keys)
    {
        if (string.IsNullOrEmpty(cursor))
        {
            return 0;
        }
        try
        {
            if (cursor.Length <= 512 && int.TryParse(keys.Unprotect(cursor), NumberStyles.None, CultureInfo.InvariantCulture,
                    out var offset) && offset > 0)
            {
                return offset;
            }
        }
        catch (CryptographicException)
        {
            // Malformed or issued for another actor, deployment or query.
        }
        throw new CatalogError(400, "Invalid team page. Restart the search.");
    }

    private static string[] Actions(Row row, bool enabled) => row switch
    {
        { Kind: "Member", Role: "TemplateManager" } => row.State == "Disabled" ? ["restore"] : ["disable"],
        { State: "Open" } => enabled ? ["replace", "revoke"] : ["revoke"],
        _ => []
    };

    internal static async Task<object> PageAsync(HttpContext c, MessageBridgeDbContext db, CatalogSettings settings,
        InvitationService service, IDataProtectionProvider protection, TimeProvider clock)
    {
        var query = c.Request.Query;
        var alias = query["alias"].ToString();
        var state = query["state"].ToString();
        if (query.Any(q => q.Key is not ("alias" or "state" or "cursor") || q.Value.Count != 1) || alias.Length > 40
            || state is not ("" or "Active" or "Disabled" or "Setting up" or "Unavailable" or "Open"
                or "Accepted" or "Expired" or "Revoked" or "Replaced"))
        {
            throw new CatalogError(400, "Invalid team filter.");
        }
        var session = (OperatorSession)c.Items[typeof(OperatorSession)]!;
        var keys = protection.CreateProtector("Team.pages.v1", settings.Scope, session.Id.ToString("D"), alias, state);
        var offset = Offset(query["cursor"], keys);
        var now = clock.GetUtcNow();
        var scope = settings.Scope;
        var members = Members(db, session);
        var invites = from i in db.Set<OperatorInvitation>()
                      join a in db.Set<OperatorAccount>() on i.CreatorId equals a.Id
                      where i.Scope == scope && a.Scope == scope
                      select new Row
                      {
                          Kind = "Invitation",
                          Id = i.Id,
                          Alias = i.Alias,
                          Role = i.Role,
                          State = i.State == "Open" && i.Expires <= now ? "Expired" : i.State,
                          Creator = a.Login,
                          Created = i.Created,
                          Changed = i.Closed ?? i.Created,
                          Expires = i.Expires,
                          MaskedEmail = i.MaskedEmail,
                          Delivery = i.Delivery,
                          Version = i.Version
                      };
        var rows = await members.Concat(invites).Where(x => (alias == "" || x.Alias.Contains(alias)) && (state == "" || x.State == state))
            .OrderBy(x => x.Alias).ThenBy(x => x.Kind).ThenBy(x => x.Id)
            .Skip(offset).Take(PageSize + 1).ToArrayAsync(c.RequestAborted);
        var enabled = service.IssuanceEnabled;
        return new
        {
            IssuanceEnabled = enabled,
            LocalInbox = LocalInbox(c.RequestServices.GetRequiredService<IConfiguration>(), settings),
            Items = rows.Take(PageSize).Select(x => new
            {
                x.Id,
                x.Alias,
                x.Kind,
                x.Role,
                x.State,
                x.Creator,
                x.Created,
                x.Changed,
                x.Expires,
                x.Version,
                x.MaskedEmail,
                x.Delivery,
                Actions = Actions(x, enabled)
            }),
            Next = rows.Length > PageSize ? keys.Protect((offset + PageSize).ToString(CultureInfo.InvariantCulture)) : null
        };
    }

    private static IQueryable<Row> Members(MessageBridgeDbContext db, OperatorSession session)
    {
        var scope = session.Account.Scope;
        var eligible = db.Set<OperatorIdentityLink>().Where(l => l.Scope == scope && l.Issuer == session.Issuer
            && l.Product == session.Product && !db.Set<IdentityProductSubject>().Any(s => s.Scope == scope
                && s.Issuer == l.Issuer && s.Product == l.Product && s.Subject == l.Subject && s.State != "active"));
        return db.Set<OperatorAccount>().Where(a => a.Scope == scope && a.Role != null)
            .Select(a => new Row
            {
                Kind = "Member",
                Id = a.Id,
                Alias = a.Login,
                Role = a.Role!,
                State = !a.Enabled ? "Disabled" :
                eligible.Any(l => l.AccountId == a.Id && l.Generation == a.Generation
                    && l.State == "active" && l.LinkedAt != null && l.ProtectedAt != null) ? "Active" :
                eligible.Any(l => l.AccountId == a.Id && l.Generation == a.Generation
                    && (l.State == "approved" || l.State == "provisioning")) ? "Setting up" : "Unavailable",
                Creator = a.Creator,
                Created = a.Created,
                Changed = a.Changed,
                Expires = null,
                MaskedEmail = null,
                Delivery = null,
                Version = a.AccessVersion
            });
    }
}
