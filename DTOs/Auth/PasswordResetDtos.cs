using System.ComponentModel.DataAnnotations;

namespace backend_stockpilot.Dtos.Auth;

public record ForgotPasswordRequest([Required, EmailAddress] string Email);

public record VerifyResetOtpRequest([Required, EmailAddress] string Email, [Required, StringLength(6, MinimumLength = 6)] string Otp);

public record VerifyResetOtpResponse(string ResetToken);

public record ResetPasswordRequest([Required] string ResetToken, [Required] string NewPassword);