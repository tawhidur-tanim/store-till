using StoreTill.Api.Data;
using StoreTill.Api.Support;

namespace StoreTill.Api.Services;

/// <summary>Checks the daily totals against the sales at 2 in the morning. After a failure it tries again in an hour.</summary>
public class NightlyCheck(IDailyTotals totals, TimeProvider clock, ILogger<NightlyCheck> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var wait = UntilNight();
        while (true)
        {
            await Task.Delay(wait, clock, stoppingToken);
            wait = await RunAsync(stoppingToken);
        }
    }

    /// <summary>Checks once, and says how long to wait before the next time.</summary>
    public async Task<TimeSpan> RunAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Logged as each one is saved, so none are lost if a later one fails.
            await totals.CheckAsync(fix => log.LogWarning("Daily totals were wrong: {Fix}", fix), stoppingToken);
            return UntilNight();
        }
        catch (Exception e) when (!stoppingToken.IsCancellationRequested)
        {
            log.LogError(e, "Could not check the daily totals. Trying again in an hour.");
            return TimeSpan.FromHours(1);
        }
    }

    private TimeSpan UntilNight()
    {
        var now = clock.GetUtcNow().UtcDateTime.ToUk();
        var night = now.Date.AddHours(2);
        return (night > now ? night : night.AddDays(1)) - now;
    }
}
