using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PaymentHub.Api.Infrastructure;
using PaymentHub.Application;
using PaymentHub.Domain;

namespace PaymentHub.Api.Controllers;

public record RegisterRequest([Required, EmailAddress, MaxLength(320)] string Email, [Required, MinLength(8), MaxLength(128)] string Password, [Required, MaxLength(120)] string FullName);
public record LoginRequest([Required] string Email, [Required] string Password);
public record UserDto(Guid Id, string Email, string FullName, UserRole Role);
public record AuthResponse(string Token, UserDto User);

[Route("api/auth")]
public class AuthController(IAppDbContext db, IPasswordHasher<User> hasher, TokenService tokens) : ApiController
{
    [HttpPost("register")]
    public async Task<ActionResult<AuthResponse>> Register(RegisterRequest request, CancellationToken ct)
    {
        var email = request.Email.Trim().ToLowerInvariant();
        if (await db.Users.AnyAsync(u => u.Email == email, ct)) throw AppException.Conflict("An account with this email already exists.");

        var user = new User { Email = email, FullName = request.FullName.Trim() };
        user.PasswordHash = hasher.HashPassword(user, request.Password);
        db.Users.Add(user);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            throw AppException.Conflict("An account with this email already exists.");
        }
        return new AuthResponse(tokens.Create(user), ToDto(user));
    }

    [HttpPost("login")]
    public async Task<ActionResult<AuthResponse>> Login(LoginRequest request, CancellationToken ct)
    {
        var email = request.Email.Trim().ToLowerInvariant();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == email, ct);
        if (user is null || hasher.VerifyHashedPassword(user, user.PasswordHash, request.Password) == PasswordVerificationResult.Failed)
            throw new AppException(401, "Invalid email or password.");
        return new AuthResponse(tokens.Create(user), ToDto(user));
    }

    [Authorize, HttpGet("me")]
    public async Task<ActionResult<UserDto>> Me(CancellationToken ct) =>
        await db.Users.FirstOrDefaultAsync(u => u.Id == UserId, ct) is { } user ? ToDto(user) : Unauthorized();

    private static UserDto ToDto(User u) => new(u.Id, u.Email, u.FullName, u.Role);
}
