using System.Text.Json;
using MessageBridge.Application.Templates;
using MessageBridge.Infrastructure.Catalog;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Sankrav.Identity.Client;

namespace MessageBridge.Admin;

internal static class Failures
{
    private static object? ManagerDetails(CatalogError error) => (error.Status, error.Details) switch
    {
        (400, List<Issue> issues) => issues.Select(i => new { i.Field, i.Message, i.BlocksSave }),
        (409, Guid revision) => revision,
        (429, DateTimeOffset retry) => retry,
        _ => null
    };

    internal static async Task RunAsync(HttpContext c, RequestDelegate next)
    {
        try
        {
            await next(c);
        }
        catch (IdentityClientException)
        {
            await Results.Json(new { error = "Identity verification unavailable.", accessUnavailable = true },
                statusCode: 503).ExecuteAsync(c);
        }
        catch (CatalogError error)
        {
            var details = c.Items[typeof(OperatorSession)] is OperatorSession { Account.Role: "TemplateManager" }
                ? ManagerDetails(error) : error.Details;
            await Results.Json(new { error = error.Message, details }, statusCode: error.Status).ExecuteAsync(c);
        }
        catch (Exception e) when (c.Request.Path == "/v1/provider-templates" && c.User.Identity?.IsAuthenticated == true &&
            e is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            await Results.Json(new { error = "Meta returned an unreadable inventory. Retry the lookup." },
                statusCode: 502).ExecuteAsync(c);
        }
        catch (DbUpdateException e) when (e is DbUpdateConcurrencyException ||
            e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            await Results.Conflict(new { error = "Version conflict. Reload and review." }).ExecuteAsync(c);
        }
        catch (Exception e) when (e is BadHttpRequestException or FormatException or JsonException or ArgumentException)
        {
            await Results.BadRequest(new { error = "Invalid input" }).ExecuteAsync(c);
        }
        catch (Exception e) when (e is NpgsqlException or DbUpdateException or HttpRequestException or TimeoutException
            or InvalidOperationException or OperationCanceledException)
        {
            var accessUnavailable = c.User.Identity?.IsAuthenticated != true;
            var error = accessUnavailable ? "Access could not be checked. Retry." : "The operation could not be completed. Retry.";
            await Results.Json(new { error, accessUnavailable, reference = c.TraceIdentifier }, statusCode: 503).ExecuteAsync(c);
        }
    }
}
