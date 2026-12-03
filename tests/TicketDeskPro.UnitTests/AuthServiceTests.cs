using Microsoft.EntityFrameworkCore;
using TicketDeskPro.Application.DTOs.Auth;
using TicketDeskPro.Application.Services;
using TicketDeskPro.Domain.Entities;
using TicketDeskPro.Shared.Exceptions;

namespace TicketDeskPro.UnitTests;

public class AuthServiceTests
{
    private static RegisterRequest ValidRegistration => new(
        "newuser@test.dev", "StrongPass1!", "New", "User", null);

    // ---------- Register ----------

    [Fact]
    public async Task Register_creates_user_with_hashed_password_and_customer_role()
    {
        using var f = new AuthTestFactory();
        await f.SeedCustomerRoleAsync();

        var result = await f.Auth.RegisterAsync(ValidRegistration);

        var user = await f.Db.Users.Include(u => u.UserRoles).FirstAsync(u => u.Id == result.UserId);
        Assert.NotEqual("StrongPass1!", user.PasswordHash);
        Assert.True(f.PasswordHasher.Verify("StrongPass1!", user.PasswordHash));
        Assert.Contains(user.UserRoles, ur => ur.Role.Name == "Customer");
        Assert.False(user.EmailVerified); // non-demo registration must verify via OTP
    }

    [Fact]
    public async Task Register_duplicate_email_throws_Conflict()
    {
        using var f = new AuthTestFactory();
        await f.SeedCustomerRoleAsync();
        await f.Auth.RegisterAsync(ValidRegistration);

        var ex = await Assert.ThrowsAsync<ConflictException>(() => f.Auth.RegisterAsync(ValidRegistration));
        Assert.Equal("CPL_001", ex.Code);
    }

    [Fact]
    public async Task Register_weak_password_throws_Validation()
    {
        using var f = new AuthTestFactory();
        await f.SeedCustomerRoleAsync();
        var weak = ValidRegistration with { Password = "abc" };

        var ex = await Assert.ThrowsAsync<ValidationException>(() => f.Auth.RegisterAsync(weak));
        Assert.Contains(ex.Failures, x => x.Field == "Password");
    }

    // ---------- Login & lockout ----------

    [Fact]
    public async Task Login_with_wrong_password_throws_Unauthorized_with_generic_message()
    {
        using var f = new AuthTestFactory();
        await f.SeedUserAsync();

        var ex = await Assert.ThrowsAsync<UnauthorizedException>(
            () => f.Auth.LoginAsync(new LoginRequest("user@test.dev", "WrongPass1!"), "1.2.3.4"));

        Assert.Equal("AUTH_001", ex.Code);
        Assert.Equal("Invalid email or password.", ex.Message);
    }

    [Fact]
    public async Task Login_with_unknown_email_gives_same_generic_error_as_bad_password()
    {
        using var f = new AuthTestFactory();

        var ex = await Assert.ThrowsAsync<UnauthorizedException>(
            () => f.Auth.LoginAsync(new LoginRequest("ghost@test.dev", "Whatever1!"), "1.2.3.4"));

        Assert.Equal("AUTH_001", ex.Code);
    }

    [Fact]
    public async Task Five_consecutive_failures_lock_the_account()
    {
        using var f = new AuthTestFactory();
        var user = await f.SeedUserAsync();

        for (var i = 0; i < AuthService.LockoutFailureThreshold; i++)
        {
            await Assert.ThrowsAsync<UnauthorizedException>(
                () => f.Auth.LoginAsync(new LoginRequest(user.Email, "bad"), "1.2.3.4"));
        }

        var ex = await Assert.ThrowsAsync<ForbiddenException>(
            () => f.Auth.LoginAsync(new LoginRequest(user.Email, "Password1!"), "1.2.3.4"));
        Assert.Equal("AUTH_005", ex.Code);
    }

    [Fact]
    public async Task Lock_still_active_at_10_minutes_when_failure_window_has_slid()
    {
        using var f = new AuthTestFactory();
        var user = await f.SeedUserAsync();

        // 5 failures 10 minutes ago: outside the 5-min counting window, but INSIDE the
        // 15-min lockout — the account must still be locked (audit bug regression test).
        for (var i = 0; i < AuthService.LockoutFailureThreshold; i++)
            f.Db.LoginAttempts.Add(new LoginAttempt
            {
                Email = user.Email,
                IsSuccess = false,
                CreatedAt = DateTime.UtcNow.AddMinutes(-10)
            });
        await f.Db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<ForbiddenException>(
            () => f.Auth.LoginAsync(new LoginRequest(user.Email, "Password1!"), "1.2.3.4"));
        Assert.Equal("AUTH_005", ex.Code);
    }

    [Fact]
    public async Task Lock_expires_after_15_minutes_and_window_slides()
    {
        using var f = new AuthTestFactory();
        var user = await f.SeedUserAsync();

        // Old failures age out of the 5-minute window entirely.
        for (var i = 0; i < 6; i++)
            f.Db.LoginAttempts.Add(new LoginAttempt
            {
                Email = user.Email,
                IsSuccess = false,
                CreatedAt = DateTime.UtcNow.AddMinutes(-20)
            });
        await f.Db.SaveChangesAsync();

        var response = await f.Auth.LoginAsync(new LoginRequest(user.Email, "Password1!"), "1.2.3.4");
        Assert.False(string.IsNullOrEmpty(response.AccessToken));
    }

    [Fact]
    public async Task Successful_login_breaks_the_failure_streak()
    {
        using var f = new AuthTestFactory();
        var user = await f.SeedUserAsync();

        for (var i = 0; i < 4; i++)
            await Assert.ThrowsAsync<UnauthorizedException>(
                () => f.Auth.LoginAsync(new LoginRequest(user.Email, "bad"), "1.2.3.4"));

        await f.Auth.LoginAsync(new LoginRequest(user.Email, "Password1!"), "1.2.3.4"); // success resets streak
        var again = await f.Auth.LoginAsync(new LoginRequest(user.Email, "Password1!"), "1.2.3.4");

        Assert.NotNull(again.AccessToken);
    }

    [Fact]
    public async Task Login_is_rate_limited_when_limiter_says_so()
    {
        using var f = new AuthTestFactory();
        await f.SeedUserAsync();
        f.RateLimiter.ShouldLimit = true;

        var ex = await Assert.ThrowsAsync<RateLimitedException>(
            () => f.Auth.LoginAsync(new LoginRequest("user@test.dev", "Password1!"), "1.2.3.4"));
        Assert.Equal("RAT_001", ex.Code);
    }

    // ---------- Refresh rotation & reuse detection ----------

    [Fact]
    public async Task Refresh_rotates_tokens_keeps_family_and_returns_new_pair()
    {
        using var f = new AuthTestFactory();
        await f.SeedUserAsync();
        var login = await f.Auth.LoginAsync(new LoginRequest("user@test.dev", "Password1!"), "1.2.3.4");

        var refreshed = await f.Auth.RefreshAsync(login.RefreshToken, "1.2.3.4");

        Assert.NotEqual(login.RefreshToken, refreshed.RefreshToken);
        Assert.False(string.IsNullOrEmpty(refreshed.AccessToken));

        var original = await f.Db.RefreshTokens.FirstAsync(t =>
            t.TokenHash == f.Tokens.HashToken(login.RefreshToken));
        var replacement = await f.Db.RefreshTokens.FirstAsync(t =>
            t.TokenHash == f.Tokens.HashToken(refreshed.RefreshToken));

        Assert.NotNull(original.RevokedAt);
        Assert.Equal(replacement.TokenHash, original.ReplacedByTokenHash);
        Assert.Equal(original.FamilyId, replacement.FamilyId); // same session family
    }

    [Fact]
    public async Task Reusing_a_revoked_token_kills_the_whole_family()
    {
        using var f = new AuthTestFactory();
        await f.SeedUserAsync();
        var login = await f.Auth.LoginAsync(new LoginRequest("user@test.dev", "Password1!"), "1.2.3.4");
        var refreshed = await f.Auth.RefreshAsync(login.RefreshToken, "1.2.3.4");

        // Attacker replays the old (already rotated) token.
        await Assert.ThrowsAsync<UnauthorizedException>(
            () => f.Auth.RefreshAsync(login.RefreshToken, "1.2.3.4"));

        // The legitimate new token is now dead too — theft forces a re-login.
        await Assert.ThrowsAsync<UnauthorizedException>(
            () => f.Auth.RefreshAsync(refreshed.RefreshToken, "1.2.3.4"));
    }

    [Fact]
    public async Task Revoke_kills_the_family_and_is_idempotent()
    {
        using var f = new AuthTestFactory();
        await f.SeedUserAsync();
        var login = await f.Auth.LoginAsync(new LoginRequest("user@test.dev", "Password1!"), "1.2.3.4");

        await f.Auth.RevokeAsync(login.RefreshToken);
        await f.Auth.RevokeAsync(login.RefreshToken); // second revoke = no-op, no throw

        await Assert.ThrowsAsync<UnauthorizedException>(
            () => f.Auth.RefreshAsync(login.RefreshToken, "1.2.3.4"));
    }

    // ---------- Email OTP verification & password reset ----------

    [Fact]
    public async Task Register_sends_otp_and_login_is_blocked_until_verified()
    {
        using var f = new AuthTestFactory();
        await f.SeedCustomerRoleAsync();
        var req = new RegisterRequest("otp@test.dev", "StrongPass1!", "Otp", "User", null);

        var reg = await f.Auth.RegisterAsync(req);
        var code = f.Email.LastCodeFor("otp@test.dev");
        Assert.False(string.IsNullOrWhiteSpace(code));
        Assert.Equal(6, code!.Length);

        var ex = await Assert.ThrowsAsync<ForbiddenException>(
            () => f.Auth.LoginAsync(new LoginRequest("otp@test.dev", "StrongPass1!"), "1.2.3.4"));
        Assert.Equal("AUTH_006", ex.Code);

        var verified = await f.Auth.VerifyOtpAsync(new VerifyOtpRequest(reg.UserId, code!));
        Assert.True(verified.Verified);

        var login = await f.Auth.LoginAsync(new LoginRequest("otp@test.dev", "StrongPass1!"), "1.2.3.4");
        Assert.NotNull(login.AccessToken);
    }

    [Fact]
    public async Task VerifyOtp_wrong_code_increments_attempts_and_fails()
    {
        using var f = new AuthTestFactory();
        await f.SeedCustomerRoleAsync();
        var reg = await f.Auth.RegisterAsync(new RegisterRequest("otp2@test.dev", "StrongPass1!", "O", "U", null));
        var real = f.Email.LastCodeFor("otp2@test.dev")!;
        var wrong = real == "000000" ? "111111" : "000000";

        var ex = await Assert.ThrowsAsync<ValidationException>(
            () => f.Auth.VerifyOtpAsync(new VerifyOtpRequest(reg.UserId, wrong)));
        Assert.Contains(ex.Failures, x => x.Field == "code");
        var stored = await f.Db.EmailVerificationCodes.FirstAsync(c => c.UserId == reg.UserId);
        Assert.Equal(1, stored.Attempts);
    }

    [Fact]
    public async Task Resend_within_cooldown_is_rate_limited()
    {
        using var f = new AuthTestFactory();
        await f.SeedCustomerRoleAsync();
        var reg = await f.Auth.RegisterAsync(new RegisterRequest("resend@test.dev", "StrongPass1!", "R", "U", null));

        var ex = await Assert.ThrowsAsync<RateLimitedException>(
            () => f.Auth.ResendOtpAsync(new ResendOtpRequest(reg.UserId)));
        Assert.Equal("RAT_001", ex.Code);
    }

    [Fact]
    public async Task ForgotPassword_issues_otp_and_reset_password_otp_works_end_to_end()
    {
        using var f = new AuthTestFactory();
        await f.SeedUserAsync();
        var login = await f.Auth.LoginAsync(new LoginRequest("user@test.dev", "Password1!"), "1.2.3.4");

        await f.Auth.ForgotPasswordAsync(new ForgotPasswordRequest("user@test.dev"));
        var code = f.Email.LastCodeFor("user@test.dev");
        Assert.False(string.IsNullOrWhiteSpace(code));

        await f.Auth.ResetPasswordOtpAsync(new ResetPasswordOtpRequest("user@test.dev", code!, "BrandNew1!"));

        await Assert.ThrowsAsync<UnauthorizedException>(
            () => f.Auth.LoginAsync(new LoginRequest("user@test.dev", "Password1!"), "1.2.3.4"));
        var relogin = await f.Auth.LoginAsync(new LoginRequest("user@test.dev", "BrandNew1!"), "1.2.3.4");
        Assert.NotNull(relogin.AccessToken);

        // Reset invalidates previously issued refresh tokens (session hijack protection).
        await Assert.ThrowsAsync<UnauthorizedException>(
            () => f.Auth.RefreshAsync(login.RefreshToken, "1.2.3.4"));
    }

    [Fact]
    public async Task Reset_with_wrong_or_expired_code_fails()
    {
        using var f = new AuthTestFactory();
        await f.SeedUserAsync();
        await f.Auth.ForgotPasswordAsync(new ForgotPasswordRequest("user@test.dev"));
        var code = f.Email.LastCodeFor("user@test.dev")!;

        await Assert.ThrowsAsync<ValidationException>(
            () => f.Auth.ResetPasswordOtpAsync(new ResetPasswordOtpRequest("user@test.dev", "999999", "BrandNew1!")));

        var stored = await f.Db.EmailVerificationCodes.FirstAsync();
        stored.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await f.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<ValidationException>(
            () => f.Auth.ResetPasswordOtpAsync(new ResetPasswordOtpRequest("user@test.dev", code, "BrandNew1!")));
    }

    [Fact]
    public async Task ForgotPassword_for_unknown_email_issues_nothing_and_does_not_throw()
    {
        using var f = new AuthTestFactory();

        await f.Auth.ForgotPasswordAsync(new ForgotPasswordRequest("nobody@test.dev"));

        Assert.Equal(0, await f.Db.EmailVerificationCodes.CountAsync());
        Assert.Equal(0, f.Email.CountFor("nobody@test.dev"));
    }

    [Fact]
    public async Task Demo_domain_users_bypass_verification_and_login_immediately()
    {
        using var f = new AuthTestFactory(); // Development env → demo bypass active
        await f.SeedCustomerRoleAsync();

        await f.Auth.RegisterAsync(new RegisterRequest("demo-agent@ticketdesk.dev", "StrongPass1!", "D", "A", null));

        Assert.Null(f.Email.LastCodeFor("demo-agent@ticketdesk.dev")); // no OTP sent
        var login = await f.Auth.LoginAsync(new LoginRequest("demo-agent@ticketdesk.dev", "StrongPass1!"), "1.2.3.4");
        Assert.NotNull(login.AccessToken);
    }

    [Fact]
    public async Task VerifyResetOtp_rejects_wrong_code_and_correct_code_does_not_consume()
    {
        using var f = new AuthTestFactory();
        await f.SeedUserAsync();
        await f.Auth.ForgotPasswordAsync(new ForgotPasswordRequest("user@test.dev"));
        var code = f.Email.LastCodeFor("user@test.dev")!;
        var wrong = code == "000000" ? "111111" : "000000";

        // Wrong code is rejected at the pre-check step (this is what the UI's "Continue" calls).
        await Assert.ThrowsAsync<ValidationException>(() =>
            f.Auth.VerifyResetOtpAsync(new VerifyResetOtpRequest("user@test.dev", wrong)));

        // Correct pre-check succeeds and does NOT consume the code.
        var ok = await f.Auth.VerifyResetOtpAsync(new VerifyResetOtpRequest("user@test.dev", code));
        Assert.True(ok.Verified);

        // The real reset still works with the SAME code (proves the pre-check was non-consuming).
        await f.Auth.ResetPasswordOtpAsync(new ResetPasswordOtpRequest("user@test.dev", code, "BrandNew1!"));
        var relogin = await f.Auth.LoginAsync(new LoginRequest("user@test.dev", "BrandNew1!"), "1.2.3.4");
        Assert.NotNull(relogin.AccessToken);
    }
}
