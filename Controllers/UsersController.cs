using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using backend_stockpilot.Data;
using backend_stockpilot.Dtos.Users;
using backend_stockpilot.Models;
using backend_stockpilot.Services;
using backend_stockpilot.Services.Interfaces;

namespace backend_stockpilot.Controllers;

[ApiController]
[Route("api/users")]
[Authorize(Roles = "Owner")]
public class UsersController(
    AppDbContext db,
    IEmailService email,
    ICurrentStore currentStore,
    ILogger<UsersController> logger) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<List<UserSummaryDto>>> List(CancellationToken ct)
    {
        // Users aren't store-filtered, so the owner sees every employee in every store.
        var users = await db.Users.AsNoTracking()
            .Include(u => u.Store)
            .OrderByDescending(u => u.CreatedAt)
            .ToListAsync(ct);
        return users.Select(UserSummaryDto.From).ToList();
    }

    [HttpPost]
    public async Task<ActionResult<UserSummaryDto>> Create(CreateUserRequest request, CancellationToken ct)
    {
        var role = request.Role!.Value;
        if (role == UserRole.Owner)
            return BadRequest(new { message = "Owner accounts can't be created from here." });

        // Tracked on purpose: it is attached to the new user below.
        var store = await db.Stores.FirstOrDefaultAsync(s => s.Id == request.StoreId && s.IsActive, ct);
        if (store is null)
            return BadRequest(new { message = "Choose an active store for this employee." });

        var address = request.Email.Trim().ToLowerInvariant();
        if (await db.Users.AnyAsync(u => u.Email == address, ct))
            return Conflict(new { message = "An account with this email already exists." });

        var temporaryPassword = PasswordPolicy.GenerateTemporary();
        var user = new User
        {
            Email = address,
            Role = role,
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(temporaryPassword),
            IsFirstLogin = true,
            Store = store,
            InvitedById = currentStore.UserId,
        };
        db.Users.Add(user);
        await db.SaveChangesAsync(ct);

        try
        {
            var invitedBy = User.FindFirst("name")?.Value ?? "The owner";
            await email.SendInvitationAsync(address, role.ToString(), temporaryPassword, invitedBy, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to send invitation email to {Email}", address);
            db.Users.Remove(user);
            await db.SaveChangesAsync(CancellationToken.None);
            return StatusCode(502, new
            {
                message = "We couldn't send the email, so the account wasn't created. Check the email settings and try again."
            });
        }

        return StatusCode(StatusCodes.Status201Created, UserSummaryDto.From(user));
    }

    [HttpPatch("{id:int}/active")]
    public async Task<ActionResult<UserSummaryDto>> SetActive(int id, SetActiveRequest request, CancellationToken ct)
    {
        if (id == currentStore.UserId)
            return BadRequest(new { message = "You can't change your own access." });

        var user = await db.Users.Include(u => u.Store).FirstOrDefaultAsync(u => u.Id == id, ct);
        if (user is null)
            return NotFound(new { message = "Account not found." });

        if (user.Role == UserRole.Owner)
            return BadRequest(new { message = "Owner accounts can't be deactivated." });

        user.IsActive = request.IsActive;
        await db.SaveChangesAsync(ct);
        return UserSummaryDto.From(user);
    }
}