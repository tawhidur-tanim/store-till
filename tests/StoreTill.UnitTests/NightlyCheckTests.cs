using Microsoft.Extensions.Logging;
using StoreTill.Api.Data;
using StoreTill.Api.Services;

namespace StoreTill.UnitTests;

public class NightlyCheckTests
{
    private class Totals : IDailyTotalsRepository
    {
        public Exception? Problem { get; set; }

        public Task CheckAsync(Action<TotalFix> fixedOne, CancellationToken stop = default)
        {
            fixedOne(new TotalFix("0116", new DateTime(2026, 6, 14), 3));
            return Problem is null ? Task.CompletedTask : Task.FromException(Problem);
        }
    }

    private class Lines : ILogger<NightlyCheck>
    {
        public List<string> Written { get; } = [];

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? problem, Func<TState, Exception?, string> text) =>
            Written.Add(text(state, problem));

        public bool IsEnabled(LogLevel level) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    }

    [Fact]
    public async Task Stopping_during_a_check_is_not_logged_as_a_fault()
    {
        var log = new Lines();
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();
        var check = new NightlyCheck(new Totals { Problem = new InvalidOperationException("Cancelled by user.") }, new Clock(), log);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.RunAsync(stop.Token));

        Assert.DoesNotContain(log.Written, line => line.StartsWith("Could not check", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_check_is_tried_again()
    {
        var totals = new Totals { Problem = new InvalidOperationException("The database is down.") };
        var log = new Lines();
        var check = new NightlyCheck(totals, new Clock(), log);

        Assert.Equal(TimeSpan.FromHours(1), await check.RunAsync(TestContext.Current.CancellationToken));

        Assert.Contains("Daily totals were wrong: store 0116, 2026-06-14: put right 3 daily totals", log.Written);

        totals.Problem = null;
        Assert.Equal(TimeSpan.FromHours(13), await check.RunAsync(TestContext.Current.CancellationToken));
    }
}
