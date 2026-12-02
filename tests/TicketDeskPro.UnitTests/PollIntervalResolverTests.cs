using TicketDeskPro.Infrastructure.BackgroundJobs;

namespace TicketDeskPro.UnitTests;

/// <summary>
/// The Production poll floor that protects a serverless DB's free compute quota:
/// anything below 900s is clamped up to 900s, higher values are honored, and
/// Development/Testing are never clamped.
/// </summary>
public class PollIntervalResolverTests
{
    [Theory]
    [InlineData(10, 900)]
    [InlineData(60, 900)]
    [InlineData(600, 900)]
    [InlineData(900, 900)]
    [InlineData(1200, 1200)]
    public void Production_enforces_900s_floor(int configured, int expected) =>
        Assert.Equal(expected, PollIntervalResolver.ResolveSeconds(configured, isProduction: true));

    [Theory]
    [InlineData(10, 10)]
    [InlineData(60, 60)]
    [InlineData(600, 600)]
    [InlineData(1200, 1200)]
    public void Development_and_testing_are_unchanged(int configured, int expected) =>
        Assert.Equal(expected, PollIntervalResolver.ResolveSeconds(configured, isProduction: false));
}
