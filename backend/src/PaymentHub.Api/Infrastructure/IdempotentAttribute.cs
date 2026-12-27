using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PaymentHub.Application;
using PaymentHub.Domain;

namespace PaymentHub.Api.Infrastructure;

/// <summary>
/// Makes a mutating endpoint safe to retry. The client sends an <c>Idempotency-Key</c> header;
/// the first request with that key executes and its response is stored, and any retry gets the
/// stored response back instead of running again.
/// <list type="bullet">
/// <item>Same key, different body → 422.</item>
/// <item>Same key while the first request is still running → 409.</item>
/// <item>The unique index on (scope, key) guarantees concurrent duplicates execute once.</item>
/// </list>
/// A failed request releases its key so it can be retried; the provider-side idempotency key is
/// derived from the same client key, so that retry still cannot double-charge.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public class IdempotentAttribute : Attribute, IAsyncResourceFilter
{
    public const string Header = "Idempotency-Key";
    public const string ReplayedHeader = "Idempotent-Replayed";

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var http = context.HttpContext;
        var ct = http.RequestAborted;
        var key = http.Request.Headers[Header].ToString();
        if (key.Length is 0 or > 255)
        {
            context.Result = Problem(400, $"The {Header} header is required (max 255 characters).");
            return;
        }

        var db = http.RequestServices.GetRequiredService<IAppDbContext>();
        var options = http.RequestServices.GetRequiredService<IOptions<BillingOptions>>().Value;
        var scope = $"{http.User.FindFirstValue("sub") ?? "anonymous"}:{http.Request.Method}:{http.Request.Path.Value?.ToLowerInvariant()}";
        var hash = await HashBodyAsync(http.Request, ct);
        var now = DateTimeOffset.UtcNow;

        var existing = await db.IdempotencyKeys.AsNoTracking().FirstOrDefaultAsync(k => k.Scope == scope && k.Key == key, ct);
        if (existing is not null && existing.ExpiresAt < now)
        {
            await db.IdempotencyKeys.Where(k => k.Id == existing.Id).ExecuteDeleteAsync(ct);
            existing = null;
        }

        IdempotencyKey? record = null;
        if (existing is null)
        {
            record = new IdempotencyKey { Scope = scope, Key = key, RequestHash = hash, ExpiresAt = now.AddHours(options.IdempotencyKeyHours) };
            db.IdempotencyKeys.Add(record);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // A concurrent request with the same key won the insert; fall through and treat it as existing.
                db.ClearTracking();
                record = null;
                existing = await db.IdempotencyKeys.AsNoTracking().FirstOrDefaultAsync(k => k.Scope == scope && k.Key == key, ct);
                if (existing is null) throw;
            }
            db.ClearTracking();
        }

        if (existing is not null)
        {
            if (existing.RequestHash != hash)
                context.Result = Problem(422, $"This {Header} was already used with a different request.");
            else if (existing.CompletedAt is null)
                context.Result = Problem(409, "A request with this Idempotency-Key is still in progress.");
            else
            {
                http.Response.Headers[ReplayedHeader] = "true";
                context.Result = new ContentResult { StatusCode = existing.ResponseStatus, Content = existing.ResponseBody, ContentType = "application/json" };
            }
            return;
        }

        var executed = await next();

        var (status, body) = Describe(executed, http);
        if (executed.Exception is not null || status >= 500)
        {
            // Use a fresh token: the key must be released even if the client has gone away.
            await db.IdempotencyKeys.Where(k => k.Id == record!.Id).ExecuteDeleteAsync(CancellationToken.None);
            return;
        }

        await db.IdempotencyKeys.Where(k => k.Id == record!.Id).ExecuteUpdateAsync(s => s
            .SetProperty(k => k.ResponseStatus, status)
            .SetProperty(k => k.ResponseBody, body)
            .SetProperty(k => k.CompletedAt, DateTimeOffset.UtcNow), CancellationToken.None);
    }

    private static async Task<string> HashBodyAsync(HttpRequest request, CancellationToken ct)
    {
        request.EnableBuffering();
        var hash = await SHA256.HashDataAsync(request.Body, ct);
        request.Body.Position = 0;
        return Convert.ToHexString(hash);
    }

    private static (int Status, string? Body) Describe(ResourceExecutedContext executed, HttpContext http)
    {
        var json = http.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
        return executed.Result switch
        {
            ObjectResult o => (o.StatusCode ?? http.Response.StatusCode, o.Value is null ? null : JsonSerializer.Serialize(o.Value, json)),
            StatusCodeResult s => (s.StatusCode, null),
            _ => (http.Response.StatusCode, null),
        };
    }

    private static ObjectResult Problem(int status, string title) =>
        new(new ProblemDetails { Status = status, Title = title }) { StatusCode = status };
}
