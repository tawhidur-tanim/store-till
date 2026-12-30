using StoreTill.Api.Services;
using StoreTill.Core;

namespace StoreTill.UnitTests;

public class CashServiceTests
{
    private static readonly DateOnly Day = new(2026, 6, 30);
    private readonly FakeCashRepository _cash = new();
    private CashService Service => new(_cash);

    [Theory]
    [InlineData(-1, "Sam", 2026)]
    [InlineData(1.005, "Sam", 2026)]
    [InlineData(1, " ", 2026)]
    [InlineData(1, "Sam", 1999)]
    public async Task A_count_that_makes_no_sense_is_not_saved(double counted, string by, int year)
    {
        Assert.False(await Service.CountAsync("0116", new DateOnly(year, 6, 30), 1, new CashCount((decimal)counted, by)));
        Assert.Empty(_cash.Counts);
    }

    [Fact]
    public async Task A_good_count_is_saved()
    {
        Assert.True(await Service.CountAsync("0116", Day, 1, new CashCount(10m, "Sam")));
        Assert.Single(_cash.Counts);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(20, false)]
    [InlineData(12, true)]
    public async Task No_difference_means_no_clues(int? counted, bool soldSince)
    {
        _cash.Totals.Add(new TillTotals(1, 1, 20m, 0m, counted, "Sam", soldSince));

        Assert.Empty(await Service.ExplainTillAsync("0116", Day, 1, TestContext.Current.CancellationToken));
        Assert.Null(_cash.LookedFor);
    }

    [Fact]
    public async Task Clues_include_counting_mistakes()
    {
        _cash.Totals.Add(new TillTotals(1, 1, 30m, 0m, 20m, "Sam"));

        var clues = await Service.ExplainTillAsync("0116", Day, 1, TestContext.Current.CancellationToken);

        Assert.Equal(-10m, _cash.LookedFor);
        Assert.Contains(clues, c => c.Kind == ClueKind.OneNote);
    }
}
