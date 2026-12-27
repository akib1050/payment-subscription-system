using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.IdentityModel.Tokens;
using PaymentHub.Application;
using PaymentHub.Domain;

namespace PaymentHub.Api.Infrastructure;

public class TokenService(IConfiguration config)
{
    public const string Issuer = "paymenthub";

    public string Create(User user)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(config["Jwt:Key"]!));
        var token = new JwtSecurityToken(Issuer, Issuer,
            claims:
            [
                new Claim("sub", user.Id.ToString()),
                new Claim("email", user.Email),
                new Claim("role", user.Role.ToString()),
            ],
            expires: DateTime.UtcNow.AddHours(12),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}

/// <summary>Turns expected application failures into RFC 7807 responses; everything else stays a 500.</summary>
public class AppExceptionHandler(IProblemDetailsService problems) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
    {
        if (exception is not AppException app) return false;
        context.Response.StatusCode = app.StatusCode;
        return await problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            Exception = exception,
            ProblemDetails = new ProblemDetails { Status = app.StatusCode, Title = app.Message },
        });
    }
}

[ApiController]
public abstract class ApiController : ControllerBase
{
    protected Guid UserId => Guid.Parse(User.FindFirstValue("sub")!);

    /// <summary>The caller's idempotency key; guaranteed present on actions marked [Idempotent].</summary>
    protected string IdempotencyKey => Request.Headers[IdempotentAttribute.Header].ToString();
}

public record Paged<T>(IReadOnlyList<T> Items, int Total, int Page, int PageSize)
{
    public static (int Page, int PageSize, int Skip) Normalize(int page, int pageSize)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        return (page, pageSize, (page - 1) * pageSize);
    }
}
