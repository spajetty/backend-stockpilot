using Microsoft.EntityFrameworkCore;

namespace backend_stockpilot.Models;

[Index(nameof(UserId))]
[Index(nameof(ResetTokenHash))]
public class PasswordReset
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public User User { get; set; } = null!;

    public string OtpHash { get; set; } = "";
    public DateTime ExpiresAt { get; set; }
    public int Attempts { get; set; }

    public string? ResetTokenHash { get; set; }
    public DateTime? ResetTokenExpiresAt { get; set; }

    public DateTime? ConsumedAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}