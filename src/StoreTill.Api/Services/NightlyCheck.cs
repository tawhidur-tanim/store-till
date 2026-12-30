using StoreTill.Api.Data;
using StoreTill.Api.Support;

namespace StoreTill.Api.Services;

public class NightlyCheck(IDailyTotalsRepository totals, TimeProvider clock, ILogger<NightlyCheck> log) : BackgroundService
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

    public async Task<TimeSpan> RunAsync(CancellationToken stoppingToken)
    {
        try
        {
            await totals.CheckAsync(fix => log.LogWarning("Daily totals were wrong: {Fix}", fix), stoppingToken);
            return UntilNight();
        }
        catch (Exception e)
        {
            // SqlClient reports a cancelled query as SqlException.
            stoppingToken.ThrowIfCancellationRequested();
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
