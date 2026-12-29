using StoreTill.Api.Services;
using StoreTill.Core;

namespace StoreTill.UnitTests;

public class CashServiceTests
{
    private static readonly DateOnly Day = new(2026, 6, 30);
    private readonly FakeCashStore _store = new();
    private CashService Service => new(_store);

    [Theory]
    [InlineData(-1, "Sam", 2026)]
    [InlineData(1.005, "Sam", 2026)]
    [InlineData(1, " ", 2026)]
    [InlineData(1, "Sam", 1999)]
    public async Task A_count_that_makes_no_sense_is_not_saved(double counted, string by, int year)
    {
        Assert.False(await Service.CountAsync("0116", new DateOnly(year, 6, 30), 1, new CashCount((decimal)counted, by)));
        Assert.Empty(_store.Counts);
    }

    [Fact]
    public async Task A_good_count_is_saved()
    {
        Assert.True(await Service.CountAsync("0116", Day, 1, new CashCount(10m, "Sam")));
        Assert.Single(_store.Counts);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(20, false)]
    [InlineData(12, true)]
    public async Task No_clues_are_looked_for_without_a_difference_to_explain(int? counted, bool soldSince)
    {
        _store.Totals.Add(new TillTotals(1, 1, 20m, 0m, counted, "Sam", soldSince));

        Assert.Empty(await Service.ExplainTillAsync("0116", Day, 1, TestContext.Current.CancellationToken));
        Assert.Null(_store.LookedFor);
    }

    [Fact]
    public async Task Clues_are_looked_for_with_the_difference_and_include_mistakes_in_counting()
    {
        _store.Totals.Add(new TillTotals(1, 1, 30m, 0m, 20m, "Sam"));

        var clues = await Service.ExplainTillAsync("0116", Day, 1, TestContext.Current.CancellationToken);

        Assert.Equal(-10m, _store.LookedFor);
        Assert.Contains(clues, c => c.Kind == ClueKind.OneNote);
    }
}
