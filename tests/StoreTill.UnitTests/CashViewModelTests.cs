using System.Net;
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

    [Fact]
    public async Task A_fault_in_the_till_while_checking_the_cash_is_written_down()
    {
        // Totals with no cash counted, which head office never sends.
        _fake.HeadOffice.Totals = new TillTotals(1, 1, 8m, 0m, null, null);

        await CheckAsync("8");

        Assert.Equal("This till has a problem. Call support.", Cash.Message);
        Assert.Contains("Could not check the cash", Assert.Single(_fake.Log.Lines));
    }

    [Theory]
    [InlineData(null, "Head office can't be reached. Try again in a moment.")]
    [InlineData(HttpStatusCode.InternalServerError, "Head office can't be reached. Try again in a moment.")]
    [InlineData(HttpStatusCode.BadRequest, "Head office did not accept the count. Call support.")]
    public async Task A_count_that_does_not_get_through_says_why(HttpStatusCode? answer, string message)
    {
        _fake.HeadOffice.Problem = new HttpRequestException("no", null, answer);

        await CheckAsync("8");

        Assert.Equal(message, Cash.Message);
        Assert.Equal(CashResult.None, Cash.Result);
    }
}
