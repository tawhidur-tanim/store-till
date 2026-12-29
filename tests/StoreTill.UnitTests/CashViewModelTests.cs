using StoreTill.Client;
using StoreTill.Core;

namespace StoreTill.UnitTests;

public class CashViewModelTests
{
    private readonly FakeTill _fake = new();
    private CashViewModel Cash => _fake.Till.Cash;

    private Task CheckAsync(string counted)
    {
        Cash.CountedCash = counted;
        return Cash.CheckCommand.ExecuteAsync(null);
    }

    [Fact]
    public async Task The_cash_is_not_checked_while_sales_are_still_waiting()
    {
        _fake.HeadOffice.Problem = new HttpRequestException();
        await _fake.SellAsync();

        await CheckAsync("8");

        Assert.Equal("Some sales have not reached head office yet, so the cash can't be checked.", Cash.Message);
        Assert.Equal(CashResult.None, Cash.Result);
    }

    [Fact]
    public async Task Short_cash_lists_what_would_explain_it()
    {
        _fake.HeadOffice.Totals = new TillTotals(1, 2, 16m, 0m, 8m, "Sam");
        _fake.HeadOffice.Clues.Add(new CashClue(ClueKind.CashShouldBeCard, 8m));

        await CheckAsync("8");

        Assert.Equal(CashResult.Short, Cash.Result);
        Assert.Equal("The till is £8.00 short. Any one of these would explain it.", Cash.Message);
        Assert.Single(Cash.Clues);
    }

    [Fact]
    public async Task A_sale_made_since_the_count_asks_for_another()
    {
        _fake.HeadOffice.Totals = new TillTotals(1, 2, 16m, 0m, 8m, "Sam", SoldSinceCount: true);

        await CheckAsync("8");

        Assert.Equal(TillTotals.CountAgain, Cash.Message);
        Assert.Equal(CashResult.None, Cash.Result);
    }
}
