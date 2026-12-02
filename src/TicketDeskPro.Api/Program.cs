using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Serilog;
using Microsoft.OpenApi;
using TicketDeskPro.Api.Middleware;
using TicketDeskPro.Api.Services;
using TicketDeskPro.Application;
using TicketDeskPro.Application.Interfaces;
using TicketDeskPro.Application.Options;
using TicketDeskPro.Infrastructure;
using TicketDeskPro.Infrastructure.Data;
using TicketDeskPro.Infrastructure.Data.Seed;

var builder = WebApplication.CreateBuilder(args);

// Expose the host environment name to the Application layer (used to gate the
// dev-only OTP console log and the demo-user OTP bypass). "HostEnvironment"
// works in both the real host and WebApplicationFactory.
builder.Configuration["HostEnvironment"] = builder.Environment.EnvironmentName;

// Structured logging (FRD §10): Serilog with JSON-ish file sink for prod,
// console for dev; CorrelationId enriched per request by the middleware.
builder.Host.UseSerilog((context, config) => config
    .ReadFrom.Configuration(context.Configuration)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("Application", "TicketDeskPro-API"));

// --- Configuration (fail fast on bad security config) ---
var jwtSection = builder.Configuration.GetSection(JwtSettings.SectionName);
var jwtSecret = jwtSection["Secret"]
    ?? throw new InvalidOperationException("JwtSettings:Secret is missing. See .env.example / README.");

// --- Services ---
builder.Services.AddApplication(builder.Configuration);
builder.Services.AddInfrastructure(builder.Configuration);

builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUserService, CurrentUserService>();

// Real-time: SignalR hub + the Application-facing notifier (Phase 4).
builder.Services.AddSignalR();
builder.Services.AddSingleton<IRealtimeNotifier, TicketDeskPro.Api.Services.SignalRRealtimeNotifier>();

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false; // we emit/consume literal claim names: sub, email, role, permissions

        // Browsers cannot set an Authorization header on a WebSocket handshake —
        // the SignalR JS client sends the token as ?access_token= on /hubs/*.
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                var accessToken = context.Request.Query["access_token"];
                if (!string.IsNullOrEmpty(accessToken) && context.HttpContext.Request.Path.StartsWithSegments("/hubs"))
                    context.Token = accessToken;
                return Task.CompletedTask;
            }
        };

        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtSection["Issuer"],
            ValidateAudience = true,
            ValidAudience = jwtSection["Audience"],
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret)),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(1),
            RoleClaimType = "role",
            NameClaimType = "sub"
        };
    });
builder.Services.AddAuthorization();

// CORS: the browser client (Vercel/localhost:3000) is cross-origin — without this
// every axios call and the SignalR negotiate POST dies in preflight.
var frontendUrl = builder.Configuration["FRONTEND_URL"] ?? "http://localhost:3000";
builder.Services.AddCors(options => options.AddPolicy("frontend", policy => policy
    .WithOrigins(frontendUrl)
    .AllowAnyHeader()
    .AllowAnyMethod()
    .AllowCredentials()));

builder.Services.AddControllers().AddJsonOptions(o =>
    o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo { Title = "TicketDesk Pro API", Version = "v1" });
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Paste the accessToken from POST /api/v1/auth/login (no 'Bearer ' prefix needed)."
    });
    options.AddSecurityRequirement(_ => new OpenApiSecurityRequirement
    {
        { new OpenApiSecuritySchemeReference("Bearer", null), new List<string>() }
    });
});

var app = builder.Build();

// --- Database: migrate + seed on startup (works on Render too — no manual step) ---
// Demo users are still opt-in: Development by default, or SeedDemoUsers=true in the
// environment (the live portfolio demo needs known credentials; audit rule stays
// "never implicitly in production").
// On serverless DB hosts (Neon free tier) the database can be PAUSED at boot
// (monthly quota exceeded, SqlState 53000). Crashing then would pin the previous
// deploy and keep the API down even after the database resumes, so the API binds
// its port and retries migrate+seed in the background; DB-backed endpoints error
// until the retry succeeds, /health stays up, and the app self-heals on resume.
var includeDemoUsers = app.Environment.IsDevelopment() || app.Configuration.GetValue<bool>("SeedDemoUsers");

async Task MigrateAndSeedAsync(CancellationToken ct)
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    if (db.Database.IsRelational()) // integration tests swap in InMemory, which has no migrations
        await db.Database.MigrateAsync(ct);
    await DbSeeder.SeedAsync(db, includeDemoUsers: includeDemoUsers, ct);
}

try
{
    await MigrateAndSeedAsync(app.Lifetime.ApplicationStopping);
}
catch (Exception ex) when (ex is not OperationCanceledException)
{
    app.Logger.LogError(ex, "Database migrate+seed failed at startup; starting the API and retrying every 60s in the background");
    _ = Task.Run(async () =>
    {
        while (!app.Lifetime.ApplicationStopping.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(60), app.Lifetime.ApplicationStopping);
            }
            catch (OperationCanceledException)
            {
                break; // shutdown
            }

            try
            {
                await MigrateAndSeedAsync(app.Lifetime.ApplicationStopping);
                app.Logger.LogInformation("Database migrate+seed succeeded on background retry");
                break;
            }
            catch (Exception retryEx) when (retryEx is not OperationCanceledException)
            {
                app.Logger.LogWarning(retryEx, "Database migrate+seed retry failed; trying again in 60s");
            }
        }
    }, app.Lifetime.ApplicationStopping);
}

// --- Pipeline (order matters: proxies first so scheme-based logic sees the truth) ---
// Render terminates TLS in front of us and forwards plain http:// — honor
// X-Forwarded-Proto so Request.IsHttps (Secure refresh cookie) is correct.
// ONLY the proto is honored: X-Forwarded-For stays untrusted so clients cannot
// spoof the login rate-limiter's IP. Clear proxy lists because Render's router
// IPs are not statically known.
var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedProto };
forwarded.KnownIPNetworks.Clear();
forwarded.KnownProxies.Clear();
app.UseForwardedHeaders(forwarded);

app.UseMiddleware<CorrelationIdMiddleware>();
app.UseMiddleware<ExceptionHandlingMiddleware>();

// Swagger is documentation only (every data endpoint still requires JWT), so it stays
// up in production — the live demo's "check the API" story needs it (Phase 8).
app.UseSwagger();
app.UseSwaggerUI();

app.UseCors("frontend");
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapHub<TicketDeskPro.Api.Hubs.NotificationHub>("/hubs/notifications");
app.MapGet("/health", () => Results.Ok(new { status = "healthy", time = DateTime.UtcNow }));

app.Run();

/// <summary>Exposes the implicit Program class to WebApplicationFactory in integration tests.</summary>
public partial class Program { }
