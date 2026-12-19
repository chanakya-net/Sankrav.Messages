using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Persistence;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace MessageBridge.Admin;

internal sealed record Login(string Account, string Password);

internal sealed class OperatorAccess(MessageBridgeDbContext db, TemplateCatalog catalog, CatalogSettings settings,
    PasswordHasher<OperatorAccount> hasher, IConfiguration config, IDataProtectionProvider keys)
{
    private static readonly string[] MediaVariants = ["Image", "Attachment"];
    private string Cookie => settings.Sender.Mode == Infrastructure.Providers.WhatsAppMode.MetaTest
        ? "__Host-mb-meta-session" : "__Host-mb-session";
    private readonly IDataProtector _protector = keys.CreateProtector("operator.v1");
    private readonly int _idle = Math.Clamp(config.GetValue("Admin:IdleMinutes", 30), 1, 240);
    private readonly int _absolute = Math.Clamp(config.GetValue("Admin:AbsoluteMinutes", 480), 1, 1440);
    private static CookieOptions Options => new() { Secure = true, HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/" };

    internal async Task ProvisionAsync(string[] args, TextReader input)
    {
        if (args[0] == "metatest-bootstrap")
        {
            if (!TestMessages.Enabled(settings, config))
            {
                throw new InvalidOperationException("MetaTest configuration required.");
            }
            await catalog.ProvisionProductAsync(TestMessages.Application);
            await CreateFirstOperatorAsync();
            return;
        }
        if (args[0] is "seed" or "local-bootstrap")
        {
            await CatalogFixtures.SeedAsync(db, settings);
            if (args[0] == "local-bootstrap")
            {
                await CreateFirstOperatorAsync();
            }
            return;
        }
        var name = args[1];
        if (!UtilityWire.ValidApp(name) || name is "provider" or "system")
        {
            throw new ArgumentException("Use a lowercase operator identifier.");
        }
        var password = args[0] == "account" ? await input.ReadLineAsync() : null;
        await using var tx = await catalog.LockAsync();
        var account = await AccountAsync(name);
        if (args[0] == "account")
        {
            if (password is not { Length: >= 14 and <= 256 })
            {
                throw new ArgumentException("Pipe a password of 14–256 characters on stdin.");
            }
            if (account == null)
            {
                account = new OperatorAccount { Scope = settings.Scope, Login = name, PasswordHash = "" };
                db.Add(account);
            }
            account.PasswordHash = hasher.HashPassword(account, password);
            account.Enabled = true;
            account.LockedUntil = null;
            account.Failures = 0;
        }
        else if (account != null)
        {
            account.Enabled = false;
        }
        if (account == null)
        {
            throw new ArgumentException("Unknown operator.");
        }
        foreach (var session in await db.Set<OperatorSession>().Where(s => s.Account.Id == account.Id).ToListAsync())
        {
            session.Revoked = true;
        }
        Audit(name, args[0] == "account" ? "Provisioned" : "Disabled account");
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    // Only the isolated Compose bootstrap commands invoke this method.
    private async Task CreateFirstOperatorAsync()
    {
        await using var tx = await catalog.LockAsync();
        if (await db.Set<OperatorAccount>().AnyAsync(a => a.Scope == settings.Scope))
        {
            return;
        }
        var directory = config["Admin:LocalDirectory"] ?? throw new InvalidOperationException("Missing local directory.");
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var account = new OperatorAccount { Scope = settings.Scope, Login = "local-admin", Enabled = true, PasswordHash = "" };
        account.PasswordHash = hasher.HashPassword(account, password);
        db.Add(account);
        Audit(account.Login, "Provisioned");
        await File.WriteAllTextAsync(Path.Combine(directory, "initial-password"), password + Environment.NewLine);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    private Task<OperatorAccount?> AccountAsync(string name) =>
        db.Set<OperatorAccount>().SingleOrDefaultAsync(a => a.Scope == settings.Scope && a.Login == name);

    private void Audit(string actor, string action) =>
        db.Add(new AuditEntry { Scope = settings.Scope, Actor = actor, Action = action });

    internal async Task<IResult> SignInAsync(HttpContext c, Login login)
    {
        if (!UtilityWire.ValidApp(login.Account) || login.Password.Length > 256)
        {
            return Results.Unauthorized();
        }
        await using var tx = await catalog.LockAsync();
        var account = await AccountAsync(login.Account);
        var now = DateTimeOffset.UtcNow;
        if (account == null || !account.Enabled || account.LockedUntil > now ||
            hasher.VerifyHashedPassword(account, account.PasswordHash, login.Password) == PasswordVerificationResult.Failed)
        {
            if (account is { Enabled: true } && !(account.LockedUntil > now) && ++account.Failures >= 5)
            {
                account.LockedUntil = now.AddMinutes(5);
                account.Failures = 0;
            }
            Audit(account?.Login ?? "unknown", "Sign-in denied");
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return Results.Json(new { error = "This account cannot access MessageBridge." }, statusCode: 403);
        }
        account.Failures = 0;
        var session = new OperatorSession { Account = account, Issued = now, LastSeen = now, Expires = now.AddMinutes(_absolute) };
        db.Add(session);
        Audit(account.Login, "Signed in");
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        c.Response.Cookies.Append(Cookie, _protector.Protect(session.Id.ToString()), Options);
        return Results.Ok();
    }

    internal async Task<OperatorSession?> ReadAsync(HttpContext c)
    {
        if (c.Request.Cookies[Cookie] is not string value)
        {
            return null;
        }
        Guid id;
        try
        {
            id = Guid.Parse(_protector.Unprotect(value));
        }
        catch (CryptographicException)
        {
            return null;
        }
        var now = DateTimeOffset.UtcNow;
        var session = await db.Set<OperatorSession>().Include(s => s.Account)
            .SingleOrDefaultAsync(s => s.Id == id && s.Account.Scope == settings.Scope);
        if (session == null || session.Revoked || session.Expires <= now || session.LastSeen.AddMinutes(_idle) <= now ||
            !session.Account.Enabled)
        {
            c.Response.Cookies.Delete(Cookie, Options);
            if (session != null && !session.Revoked)
            {
                session.Revoked = true;
                Audit(session.Account.Login, "Session ended");
                await db.SaveChangesAsync();
                if (!session.Account.Enabled)
                {
                    await DeniedAsync(c, session.Account.Login);
                    throw new CatalogError(403, "Account disabled");
                }
            }
            return null;
        }
        c.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, session.Account.Login),
            new Claim(ClaimTypes.NameIdentifier, session.Id.ToString())], "local"));
        return session;
    }

    internal async Task DeniedAsync(HttpContext context, string? actor = null)
    {
        if (context.Request.Path.StartsWithSegments("/v1/messages") || context.Request.Path.StartsWithSegments("/v1/usage") ||
            context.Request.Path.StartsWithSegments("/v1/statements") || context.Request.Path.StartsWithSegments("/v1/audit") ||
            context.Request.Path.StartsWithSegments("/v1/applications") ||
            context.Request.Path.StartsWithSegments("/v1/deliveries") || context.Request.Path.StartsWithSegments("/v1/identity"))
        {
            var operation = context.Request.Path.StartsWithSegments("/v1/identity") ? "identity rotation" :
                HttpMethods.IsGet(context.Request.Method) ? "read" : "change";
            Audit(actor ?? context.User.Identity?.Name ?? "unverified", "Denied " + operation);
            await db.SaveChangesAsync();
        }
    }

    internal async Task TouchAsync(OperatorSession session)
    {
        session.LastSeen = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
    }

    internal async Task<IResult> SignOutAsync(HttpContext c, OperatorSession session)
    {
        session.Revoked = true;
        Audit(session.Account.Login, "Signed out");
        await db.SaveChangesAsync();
        c.Response.Cookies.Delete(Cookie, Options);
        return Results.Ok();
    }

    internal object Info(OperatorSession s, string? csrf) => new
    {
        s.Account.Login,
        settings.Environment,
        settings.Scope,
        TestRecipient = TestMessages.Enabled(settings, config) ? "••••" + settings.Sender.AllowedTestRecipient[^4..] : null,
        TestMedia = MediaVariants.Where(v => UtilityWire.ValidId(config["Admin:TestFiles:" + v])).ToArray(),
        settings.ProviderWrites,
        settings.Locales,
        settings.Simulation,
        settings.MaxBytes,
        settings.FreshMinutes,
        s.Expires,
        IdleExpires = s.LastSeen.AddMinutes(_idle),
        csrf
    };
}

internal static class AccessRoutes
{
    internal static void MapAccess(this WebApplication app)
    {
        app.MapGet("/auth/start", (HttpContext c, IAntiforgery xsrf, CatalogSettings config) =>
            Results.Ok(new { config.Environment, csrf = xsrf.GetAndStoreTokens(c).RequestToken }));
        app.MapPost("/auth/sign-in", async (HttpContext c, Login login, OperatorAccess access, IAntiforgery xsrf) =>
            await xsrf.IsRequestValidAsync(c) ? await access.SignInAsync(c, login) : Csrf());
        app.MapPost("/auth/sign-out", async (HttpContext c, OperatorAccess access, IAntiforgery xsrf) =>
        {
            var session = await access.ReadAsync(c);
            if (session == null)
            {
                return Results.Ok();
            }
            return await xsrf.IsRequestValidAsync(c) ? await access.SignOutAsync(c, session) : Csrf();
        });
        app.MapPost("/v1/session/activity", () => Results.NoContent()).AddEndpointFilter(Protect);
        app.MapGet("/v1/session", async (HttpContext c, OperatorAccess access, IAntiforgery xsrf) =>
            await access.ReadAsync(c) is { } s ? Results.Ok(access.Info(s, xsrf.GetAndStoreTokens(c).RequestToken))
                : Results.Unauthorized());
    }

    private static IResult Csrf() => Results.Json(new { error = "InvalidCSRF" }, statusCode: 403);

    internal static async ValueTask<object?> Protect(EndpointFilterInvocationContext call, EndpointFilterDelegate next)
    {
        var c = call.HttpContext;
        var access = c.RequestServices.GetRequiredService<OperatorAccess>();
        var session = await access.ReadAsync(c);
        if (session == null)
        {
            await access.DeniedAsync(c);
            return Results.Unauthorized();
        }
        if (!HttpMethods.IsGet(c.Request.Method) && !await c.RequestServices.GetRequiredService<IAntiforgery>().IsRequestValidAsync(c))
        {
            await access.DeniedAsync(c);
            return Csrf();
        }
        if (c.Request.Headers["X-Activity"] == "user")
        {
            await access.TouchAsync(session);
        }
        return await next(call);
    }
}
