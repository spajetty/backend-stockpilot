using Google.Apis.Auth;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using backend_stockpilot.Data;
using backend_stockpilot.Dtos.Auth;
using backend_stockpilot.Models;
using backend_stockpilot.Options;
using backend_stockpilot.Services.Interfaces;

namespace backend_stockpilot.Controllers;

[ApiController]
[Route("api/auth")]
public class AuthController(
    AppDbContext db, ITokenService tokens, IOptions<GoogleOptions> google,
    IEmailService email, ILogger<AuthController> logger) : ControllerBase
{
    private static readonly string DummyHash = BCrypt.Net.BCrypt.HashPassword("not-a-real-password");

    private const int OtpMinutes = 10;
    private const int MaxOtpAttempts = 5;
    private const int ResendCooldownSeconds = 60;

    private static string Sha256(string value) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));

    private const string DeactivatedMessage = "Your access to StockPilot has been disabled by the owner. Contact the owner to restore it.";

    [HttpPost("login")]
    [AllowAnonymous]
    public async Task<ActionResult<LoginResponse>> Login(LoginRequest request)
    {
        var addr = request.Email.Trim().ToLowerInvariant();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == addr);

        var passwordOk = BCrypt.Net.BCrypt.Verify(request.Password, user?.PasswordHash ?? DummyHash);

        if (user is null || !passwordOk)
            return Unauthorized(new { message = "Invalid email or password." });

        if (!user.IsActive)
            return StatusCode(403, new { message = DeactivatedMessage });

        return Ok(BuildResponse(user));
    }

    [HttpPost("forgot-password")]
    [AllowAnonymous]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordRequest request, CancellationToken ct)
    {
        // Same response whether or not the account exists, so this can't be used to probe emails
        var ok = Ok(new { message = "If an account exists for that email, a code has been sent." });

        var addr = request.Email.Trim().ToLowerInvariant();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == addr, ct);
        if (user is null || !user.IsActive) return ok;

        var now = DateTime.UtcNow;

        var open = await db.PasswordResets
            .Where(r => r.UserId == user.Id && r.ConsumedAt == null)
            .ToListAsync(ct);

        var latest = open.MaxBy(r => r.CreatedAt);
        if (latest is not null && (now - latest.CreatedAt).TotalSeconds < ResendCooldownSeconds) return ok;

        // Only the newest code is valid
        foreach (var r in open) r.ConsumedAt = now;

        var otp = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        db.PasswordResets.Add(new PasswordReset
        {
            UserId = user.Id,
            OtpHash = BCrypt.Net.BCrypt.HashPassword(otp),
            ExpiresAt = now.AddMinutes(OtpMinutes),
            CreatedAt = now,
        });
        await db.SaveChangesAsync(ct);

        try
        {
            await email.SendPasswordResetOtpAsync(user.Email, otp, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to send password reset code to {Email}", user.Email);
        }

        return ok;
    }

    [HttpPost("verify-reset-otp")]
    [AllowAnonymous]
    public async Task<ActionResult<VerifyResetOtpResponse>> VerifyResetOtp(VerifyResetOtpRequest request, CancellationToken ct)
    {
        var invalid = BadRequest(new { message = "Invalid or expired code." });

        var addr = request.Email.Trim().ToLowerInvariant();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == addr, ct);
        if (user is null || !user.IsActive) return invalid;

        var now = DateTime.UtcNow;
        var reset = await db.PasswordResets
            .Where(r => r.UserId == user.Id && r.ConsumedAt == null && r.ResetTokenHash == null && r.ExpiresAt > now)
            .OrderByDescending(r => r.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (reset is null || reset.Attempts >= MaxOtpAttempts) return invalid;

        reset.Attempts++;

        if (!BCrypt.Net.BCrypt.Verify(request.Otp, reset.OtpHash))
        {
            await db.SaveChangesAsync(ct);
            return invalid;
        }

        var rawToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        reset.ResetTokenHash = Sha256(rawToken);
        reset.ResetTokenExpiresAt = now.AddMinutes(10);
        await db.SaveChangesAsync(ct);

        return Ok(new VerifyResetOtpResponse(rawToken));
    }

    [HttpPost("reset-password")]
    [AllowAnonymous]
    public async Task<IActionResult> ResetPassword(ResetPasswordRequest request, CancellationToken ct)
    {
        var pw = request.NewPassword;
        if (pw.Length < 8 || !Regex.IsMatch(pw, "[A-Za-z]") || !Regex.IsMatch(pw, @"\d"))
            return BadRequest(new { message = "Your password doesn't meet the requirements." });

        var hash = Sha256(request.ResetToken);
        var now = DateTime.UtcNow;

        var reset = await db.PasswordResets
            .Include(r => r.User)
            .FirstOrDefaultAsync(r => r.ResetTokenHash == hash && r.ConsumedAt == null && r.ResetTokenExpiresAt > now, ct);

        if (reset is null || !reset.User.IsActive)
            return BadRequest(new { message = "This reset link has expired. Please start again." });

        reset.User.PasswordHash = BCrypt.Net.BCrypt.HashPassword(pw);
        reset.ConsumedAt = now;
        await db.SaveChangesAsync(ct);

        return NoContent();
    }

    [HttpPost("google")]
    [AllowAnonymous]
    public async Task<ActionResult<LoginResponse>> GoogleLogin(GoogleLoginRequest request)
    {
        var clientId = google.Value.ClientId;
        if (string.IsNullOrWhiteSpace(clientId))
            return StatusCode(503, new { message = "Google sign-in isn't configured on the server." });

        GoogleJsonWebSignature.Payload payload;
        try
        {
            payload = await GoogleJsonWebSignature.ValidateAsync(
                request.IdToken,
                new GoogleJsonWebSignature.ValidationSettings { Audience = new[] { clientId } });
        }
        catch (InvalidJwtException)
        {
            return Unauthorized(new { message = "Google sign-in failed. Please try again." });
        }

        if (!payload.EmailVerified)
            return Unauthorized(new { message = "Your Google email address isn't verified." });

        var addr = payload.Email.Trim().ToLowerInvariant();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == addr);

        if (user is null)
            return StatusCode(403, new
            {
                message = "This Google account isn't registered in StockPilot. Ask the owner to add your email address."
            });

        if (!user.IsActive)
            return StatusCode(403, new { message = DeactivatedMessage });

        if (user.GoogleSubject is null)
        {
            user.GoogleSubject = payload.Subject;
            await db.SaveChangesAsync();
        }
        else if (user.GoogleSubject != payload.Subject)
        {
            return Unauthorized(new { message = "This email is linked to a different Google account." });
        }

        return Ok(BuildResponse(user));
    }

    [HttpGet("me")]
    [Authorize(Policy = "SetupAllowed")]
    public async Task<ActionResult<UserDto>> Me()
    {
        if (!int.TryParse(User.FindFirst("sub")?.Value, out var id)) return Unauthorized();

        var user = await db.Users.FindAsync(id);
        if (user is null || !user.IsActive) return Unauthorized();

        return UserDto.From(user);
    }

    private LoginResponse BuildResponse(User user)
    {
        var (token, expiresAt) = tokens.CreateToken(user);
        return new LoginResponse(token, expiresAt, UserDto.From(user));
    }
}