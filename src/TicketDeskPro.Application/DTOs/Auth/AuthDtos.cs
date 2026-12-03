namespace TicketDeskPro.Application.DTOs.Auth;

public record RegisterRequest(string Email, string Password, string FirstName, string LastName, string? Phone);

public record LoginRequest(string Email, string Password);

public record ForgotPasswordRequest(string Email);

/// <summary>Step 2 of registration: confirm the emailed one-time code.</summary>
public record VerifyOtpRequest(Guid UserId, string Code);

public record VerifyOtpResponse(bool Verified);

/// <summary>Re-send a fresh code (rate-limited to 1/minute).</summary>
public record ResendOtpRequest(Guid UserId);

/// <summary>Password reset with an emailed code. Keyed by email (no user enumeration).</summary>
public record ResetPasswordOtpRequest(string Email, string Code, string NewPassword);

/// <summary>Pre-check a reset code (from the "Continue" button) without consuming it.</summary>
public record VerifyResetOtpRequest(string Email, string Code);

public record UpdateProfileRequest(string FirstName, string LastName, string? Phone);

public record AuthUserDto(Guid Id, string Email, string FirstName, string LastName, IReadOnlyList<string> Roles);

public record AuthResponse(
    string AccessToken,
    // Cookie-only transport: XSS can never read the refresh token from JSON.
    // Stays a property for the service layer/unit tests; the controller ships
    // it in an HttpOnly Set-Cookie header instead.
    [property: System.Text.Json.Serialization.JsonIgnore] string RefreshToken,
    AuthUserDto User);

public record RegisterResponse(Guid UserId, string Message);

public record UserProfileResponse(
    Guid Id,
    string Email,
    string FirstName,
    string LastName,
    string? Phone,
    bool IsActive,
    IReadOnlyList<string> Roles,
    IReadOnlyList<string> Permissions,
    DateTime CreatedAt);
