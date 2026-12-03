using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using TicketDeskPro.Application.DTOs.Auth;
using TicketDeskPro.Application.Interfaces;
using TicketDeskPro.Application.Options;
using TicketDeskPro.Application.Services;
using TicketDeskPro.Application.Validators.Auth;
using TicketDeskPro.Domain.Entities;
using TicketDeskPro.Domain.Interfaces;
using TicketDeskPro.Infrastructure.Data;
using TicketDeskPro.Infrastructure.Repositories;
using TicketDeskPro.Infrastructure.Services;
using TicketDeskPro.Shared.Constants;

namespace TicketDeskPro.UnitTests;

/// <summary>Builds a real AuthService over an EF InMemory database — no mocks of DbContext.</summary>
public sealed class AuthTestFactory : IDisposable
{
    public AppDbContext Db { get; }
    public AuthService Auth { get; }
    public TokenService Tokens { get; }
    public BcryptPasswordHasher PasswordHasher { get; }
    public FakeRateLimiter RateLimiter { get; } = new();
    public FakeCurrentUser CurrentUser { get; } = new();
    public FakeEmailService Email { get; } = new();

    private readonly string _dbName = $"tests-{Guid.NewGuid()}";

    public AuthTestFactory()
    {
        Db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(_dbName)
            .Options);

        var jwt = Options.Create(new JwtSettings
        {
            Secret = new string('s', 64),
            Issuer = "TicketDeskPro",
            Audience = "TicketDeskProClient",
            AccessTokenMinutes = 15,
            RefreshTokenDays = 7
        });

        Tokens = new TokenService(jwt);
        PasswordHasher = new BcryptPasswordHasher();
        var configuration = new FakeConfiguration(new Dictionary<string, string?>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Development"
        });

        Auth = new AuthService(
            new EfUserRepository(Db),
            new EfRoleRepository(Db),
            new EfRefreshTokenRepository(Db),
            new EfLoginAttemptRepository(Db),
            new EfEmailVerificationCodeRepository(Db),
            new UnitOfWork(Db),
            PasswordHasher,
            Tokens,
            RateLimiter,
            CurrentUser,
            Email,
            configuration,
            new RegisterRequestValidator(),
            new LoginRequestValidator(),
            new UpdateProfileRequestValidator(),
            new ForgotPasswordRequestValidator(),
            new VerifyOtpRequestValidator(),
            new ResendOtpRequestValidator(),
            new ResetPasswordOtpRequestValidator(),
            new VerifyResetOtpRequestValidator(),
            jwt);
    }

    /// <summary>Seeds the Customer role (as the real seeder does) and returns it.</summary>
    public async Task<Role> SeedCustomerRoleAsync()
    {
        var role = new Role
        {
            Id = Guid.NewGuid(),
            Name = AppRoles.Customer,
            IsSystem = true
        };
        Db.Roles.Add(role);
        await Db.SaveChangesAsync();
        return role;
    }

    /// <summary>Seeds an already-verified active user (so existing login tests keep passing).</summary>
    public async Task<User> SeedUserAsync(string email = "user@test.dev", string password = "Password1!", bool emailVerified = true)
    {
        var role = await Db.Roles.FirstOrDefaultAsync(r => r.Name == AppRoles.Customer)
                   ?? await SeedCustomerRoleAsync();

        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = email,
            PasswordHash = PasswordHasher.Hash(password),
            FirstName = "Test",
            LastName = "User",
            IsActive = true,
            EmailVerified = emailVerified
        };
        user.UserRoles.Add(new UserRole { User = user, Role = role });
        Db.Users.Add(user);
        await Db.SaveChangesAsync();
        return user;
    }

    public void Dispose() => Db.Dispose();
}

public class FakeEmailService : IEmailService
{
    private readonly List<(string To, string Code)> _sent = new();

    public Task SendAsync(string toEmail, string subject, string htmlBody, CancellationToken ct = default)
    {
        var match = Regex.Match(subject + " " + htmlBody, @"\b(\d{6})\b");
        _sent.Add((toEmail, match.Success ? match.Groups[1].Value : string.Empty));
        return Task.CompletedTask;
    }

    /// <summary>The most recently emailed 6-digit code for an address (test helper).</summary>
    public string? LastCodeFor(string email) =>
        _sent.Where(s => s.To == email).Select(s => s.Code).LastOrDefault();

    public int CountFor(string email) => _sent.Count(s => s.To == email);
}

/// <summary>Minimal IConfiguration for tests (indexer only).</summary>
public sealed class FakeConfiguration : IConfiguration
{
    private readonly Dictionary<string, string?> _values;
    public FakeConfiguration(Dictionary<string, string?> values) => _values = values;

    public string? this[string key]
    {
        get => _values.TryGetValue(key, out var v) ? v : null;
        set => _values[key] = value;
    }

    public IEnumerable<IConfigurationSection> GetChildren() => Array.Empty<IConfigurationSection>();
    public IChangeToken GetReloadToken() => throw new NotSupportedException();
    public IConfigurationSection GetSection(string key) => throw new NotSupportedException();
}

public class FakeRateLimiter : ILoginRateLimiter
{
    public bool ShouldLimit { get; set; }
    public int ResetCallCount { get; private set; }

    public Task CheckAndRecordAsync(string ipAddress, string email, CancellationToken ct = default) =>
        ShouldLimit
            ? throw new TicketDeskPro.Shared.Exceptions.RateLimitedException(ErrorCodes.AuthRateLimited, "Too many login attempts. Try again later.")
            : Task.CompletedTask;

    public Task ResetAsync(string ipAddress, string email, CancellationToken ct = default)
    {
        ResetCallCount++;
        return Task.CompletedTask;
    }
}

public class FakeCurrentUser : ICurrentUserService
{
    public Guid? UserId { get; set; }
    public string? Email { get; set; }
    public bool IsAuthenticated => UserId is not null;
}
