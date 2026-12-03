using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace TicketDeskPro.IntegrationTests;

/// <summary>
/// Full email-OTP loop over the real pipeline: register → (captured OTP) → verify → login,
/// and forgot-password → OTP → reset → login with the new password.
/// </summary>
public class AuthOtpTests : IClassFixture<TicketApiFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly TicketApiFactory _factory;

    public AuthOtpTests(TicketApiFactory factory) => _factory = factory;

    private static string Token(JsonElement doc) =>
        doc.GetProperty("data").GetProperty("accessToken").GetString()!;

    [Fact]
    public async Task Register_verify_otp_then_login_works()
    {
        var client = _factory.CreateClient();
        var email = $"otp-{Guid.NewGuid():N}@example.test";
        const string password = "Passw0rd!x";

        var reg = await client.PostAsJsonAsync("/api/v1/auth/register",
            new { email, password, firstName = "Otp", lastName = "Tester" });
        Assert.Equal(HttpStatusCode.Created, reg.StatusCode);

        var regDoc = JsonSerializer.Deserialize<JsonElement>(await reg.Content.ReadAsStringAsync(), Json);
        var userId = regDoc.GetProperty("data").GetProperty("userId").GetGuid();

        // Account is not verified yet → login is blocked with AUTH_006.
        var blocked = await client.PostAsJsonAsync("/api/v1/auth/login", new { email, password });
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        Assert.Contains("AUTH_006", await blocked.Content.ReadAsStringAsync());

        var code = _factory.EmailCapture.LastCodeFor(email);
        Assert.False(string.IsNullOrWhiteSpace(code));

        var verify = await client.PostAsJsonAsync("/api/v1/auth/verify-otp", new { userId, code });
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);

        var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { email, password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    [Fact]
    public async Task Forgot_password_otp_then_reset_and_login_with_new_password()
    {
        var client = _factory.CreateClient();
        // Demo domain → pre-verified so we have a logged-in account to reset.
        var email = $"reset-{Guid.NewGuid():N}@ticketdesk.dev";
        const string oldPassword = "Passw0rd!x";
        const string newPassword = "BrandNew1!";

        var reg = await client.PostAsJsonAsync("/api/v1/auth/register",
            new { email, password = oldPassword, firstName = "Reset", lastName = "Tester" });
        Assert.Equal(HttpStatusCode.Created, reg.StatusCode);

        var forgot = await client.PostAsJsonAsync("/api/v1/auth/forgot-password", new { email });
        Assert.Equal(HttpStatusCode.OK, forgot.StatusCode);

        var code = _factory.EmailCapture.LastCodeFor(email);
        Assert.False(string.IsNullOrWhiteSpace(code));

        // Wrong code must be rejected by the pre-check (the UI "Continue"), NOT only at final submit.
        var wrong = code == "000000" ? "111111" : "000000";
        var wrongCheck = await client.PostAsJsonAsync("/api/v1/auth/verify-reset-otp", new { email, code = wrong });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrongCheck.StatusCode);

        var okCheck = await client.PostAsJsonAsync("/api/v1/auth/verify-reset-otp", new { email, code });
        Assert.Equal(HttpStatusCode.OK, okCheck.StatusCode);

        var reset = await client.PostAsJsonAsync("/api/v1/auth/reset-password-otp",
            new { email, code, newPassword });
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);

        var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { email, password = newPassword });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }
}
