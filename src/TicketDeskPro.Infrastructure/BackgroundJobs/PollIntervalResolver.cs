namespace TicketDeskPro.Infrastructure.BackgroundJobs;

/// <summary>
/// Resolves a background worker's effective poll interval. In Production a floor
/// (>= 900s) is enforced so a serverless database (Neon free tier) is never polled
/// faster than the free CU budget allows. An explicit value above the floor is
/// still honored; Development/Testing keep the fast defaults for feedback.
/// </summary>
public static class PollIntervalResolver
{
    /// <summary>Slowest-fast poll allowed in Production: 900s (15 min).</summary>
    public const int ProductionFloorSeconds = 900;

    /// <summary>Clamp the configured seconds up to the production floor while in production.</summary>
    public static int ResolveSeconds(int configuredSeconds, bool isProduction) =>
        isProduction ? Math.Max(configuredSeconds, ProductionFloorSeconds) : configuredSeconds;
}
