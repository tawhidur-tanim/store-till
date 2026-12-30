using System.Net.Http.Json;
using StoreTill.Client;
using StoreTill.Core;

namespace StoreTill.Tests;

public sealed class TillCashTests(SqlServer sql) : TillTestBase(sql)
{
    [Fact]
    public async Task The_cash_result_says_match_short_or_over()
    {
        var (till, _) = await OpenAsync("T50");
        await till.Sync.RunAsync();
        await SellAsync(till);
        async Task<CashResult> CountAsync(string cash)
        {
            till.Cash.CountedCash = cash;
            await till.Cash.CheckCommand.ExecuteAsync(null);
            return till.Cash.Result;
        }

        Assert.Equal(CashResult.Short, await CountAsync("5"));
        Assert.Equal(CashResult.Over, await CountAsync("9"));
        Assert.Equal(CashResult.Matches, await CountAsync("8"));
        Assert.Equal(CashResult.None, await CountAsync("abc"));

        await CountAsync("8");
        till.Cash.Day = till.Cash.Day!.Value.AddDays(-1);
        Assert.Equal(CashResult.None, till.Cash.Result);
    }

    [Fact]
    public async Task Cash_is_not_checked_until_every_sale_is_uploaded()
    {
        var (till, _) = await OpenAsync("T4");
        await till.Sync.RunAsync();
        State = NetworkState.Down;
        await SellAsync(till);

        till.Cash.CountedCash = "£7.50";
        await till.Cash.CheckCommand.ExecuteAsync(null);
        Assert.StartsWith("Some sales have not reached head office", till.Cash.Message);

        State = NetworkState.Up;
        await till.Cash.CheckCommand.ExecuteAsync(null);
        Assert.StartsWith("The till is £0.50 short.", till.Cash.Message);
    }

    private sealed class AfterCount(Func<Task> happens) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var response = await base.SendAsync(request, cancel);
            if (request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.StartsWith("/cash/"))
            {
                // Head office times are only to the millisecond.
                await Task.Delay(20, cancel);
                await happens();
            }
            return response;
        }
    }

    [Fact]
    public async Task A_sale_after_the_count_means_counting_again()
    {
        var other = await Sql.TillClientAsync("T39");
        var sale = Make.Sale("T39", barcode: TShirt, name: "White T-shirt", day: Today);
        var (till, _) = await OpenAsync("T39", between: new AfterCount(() => other.PostAsJsonAsync("sales", new[] { sale })));
        await till.Sync.RunAsync();

        till.Cash.CountedCash = "0";
        await till.Cash.CheckCommand.ExecuteAsync(null);

        Assert.Equal("Sales were made after this count. Count again.", till.Cash.Message);
        Assert.Empty(till.Cash.Clues);
    }

    [Fact]
    public async Task A_fast_clock_needs_no_recount_each_time()
    {
        var clock = new Clock { Now = DateTimeOffset.UtcNow };
        // From noon, so the sale can't be dated tomorrow.
        clock.Now = Noon.AddMinutes(4);
        var (till, _) = await OpenAsync("T46", clock);
        await till.Sync.RunAsync();
        await SellAsync(till);
        clock.Pass(TimeSpan.FromMinutes(1));

        till.Cash.CountedCash = "0";
        await till.Cash.CheckCommand.ExecuteAsync(null);
        Assert.StartsWith("The till is £8.00 short.", till.Cash.Message);

        clock.Pass(TimeSpan.FromMinutes(1));
        // Head office's clock only moves every few ms.
        await Task.Delay(50, TestContext.Current.CancellationToken);
        await SellAsync(till);
        await till.Sync.RunAsync();
        Assert.True((await HeadOfficeTotalsAsync("T46")).SoldSinceCount);
    }

    [Fact]
    public async Task Fixing_the_clock_needs_no_new_count()
    {
        var clock = new Clock { Now = DateTimeOffset.UtcNow };
        clock.Now = Noon.AddHours(1);
        var (till, _) = await OpenAsync("T47", clock);
        await till.Sync.RunAsync();
        await SellAsync(till);
        await till.Sync.RunAsync();
        clock.Now = clock.Now.AddHours(-1);

        till.Cash.CountedCash = "0";
        await till.Cash.CheckCommand.ExecuteAsync(null);

        Assert.StartsWith("The till is £8.00 short.", till.Cash.Message);
    }

    [Fact]
    public async Task A_short_till_points_to_the_card_sale()
    {
        var (till, _) = await OpenAsync("T7");
        await till.Sync.RunAsync();
        await SellAsync(till);

        till.Cash.CountedCash = "0";
        await till.Cash.CheckCommand.ExecuteAsync(null);

        Assert.Equal("The till is £8.00 short. Any one of these would explain it.", till.Cash.Message);
        var clue = Assert.Single(till.Cash.Clues);
        Assert.Equal("1 x White T-shirt", clue.Items);
        Assert.StartsWith("Entered as cash.", clue.Explanation);

        till.Cash.CountedCash = "8";
        await till.Cash.CheckCommand.ExecuteAsync(null);
        Assert.Equal("The cash matches the sales.", till.Cash.Message);
        Assert.Empty(till.Cash.Clues);
    }

    [Fact]
    public async Task Signing_out_mid_cash_check_keeps_the_name()
    {
        var (till, _) = await OpenAsync("T21");
        await till.Sync.RunAsync();
        await SellAsync(till);
        State = NetworkState.Slow;
        till.Cash.CountedCash = "8";
        var check = till.Cash.CheckCommand.ExecuteAsync(null);
        till.SignOutCommand.Execute(null);
        await check;
        // Nothing is left on screen for whoever signs in next.
        Assert.Equal(("Count the cash, without the float.", "", CashResult.None), (till.Cash.Message, till.Cash.CountedCash, till.Cash.Result));
        Assert.Equal("Alex", (await HeadOfficeTotalsAsync("T21")).CountedBy);
    }

    [Fact]
    public async Task Cash_can_be_counted_for_the_day_before()
    {
        var (till, sales) = await OpenAsync("T16");
        await till.Sync.RunAsync();
        var yesterday = Today.AddDays(-1);
        sales.Save(Make.Sale("T16", barcode: TShirt, name: "White T-shirt", at: DateTimeOffset.UtcNow.AddDays(-1), day: yesterday));

        till.Cash.Day = yesterday.ToDateTime(default);
        till.Cash.CountedCash = "8";
        await till.Cash.CheckCommand.ExecuteAsync(null);
        Assert.Equal("The cash matches the sales.", till.Cash.Message);

        till.Cash.Day = null;
        await till.Cash.CheckCommand.ExecuteAsync(null);
        Assert.Equal("Choose the day.", till.Cash.Message);
    }

    [Fact]
    public async Task Yesterdays_cash_check_is_cleared_on_a_new_day()
    {
        var clock = new Clock { Now = DateTimeOffset.UtcNow };
        var (till, _) = await OpenAsync("T35", clock);
        await till.Sync.RunAsync();
        await SellAsync(till);
        till.Cash.CountedCash = "0";
        await till.Cash.CheckCommand.ExecuteAsync(null);

        till.Cash.OpenCommand.Execute(null);
        Assert.Equal("0", till.Cash.CountedCash);
        Assert.NotEmpty(till.Cash.Clues);

        clock.Pass(TimeSpan.FromDays(1));
        till.Cash.OpenCommand.Execute(null);
        AssertCleared(till.Cash);

        till.Cash.Day = till.Cash.Day!.Value.AddDays(-1);
        till.Cash.CountedCash = "8";
        await till.Cash.CheckCommand.ExecuteAsync(null);
        till.Cash.OpenCommand.Execute(null);
        AssertCleared(till.Cash);

        var today = till.Cash.Day;
        till.Cash.Day = today!.Value.AddDays(-1);
        till.Cash.CountedCash = "8";
        await till.Cash.CheckCommand.ExecuteAsync(null);
        till.Cash.Day = today;
        Assert.Equal("Count the cash, without the float.", till.Cash.Message);
        Assert.Empty(till.Cash.Clues);
    }

    [Fact]
    public async Task A_check_given_up_on_leaves_no_message()
    {
        var (till, _) = await OpenAsync("T41");
        await till.Sync.RunAsync();
        till.Cash.CountedCash = "5";
        await till.Cash.CheckCommand.ExecuteAsync(null);
        State = NetworkState.Slow;
        var check = till.Cash.CheckCommand.ExecuteAsync(null);

        till.Cash.Day = till.Cash.Day!.Value.AddDays(-1);
        await check;

        Assert.Equal("Count the cash, without the float.", till.Cash.Message);
        Assert.Empty(till.Cash.Clues);
    }

    [Fact]
    public async Task A_late_failure_for_another_day_is_ignored()
    {
        var (till, _) = await OpenAsync("T45");
        await till.Sync.RunAsync();
        State = NetworkState.Slow;
        till.Cash.CountedCash = "5";
        var check = till.Cash.CheckCommand.ExecuteAsync(null);

        till.Cash.Day = till.Cash.Day!.Value.AddDays(-1);
        State = NetworkState.LosesReplies;
        await check;

        Assert.Equal("Count the cash, without the float.", till.Cash.Message);
    }

    [Fact]
    public async Task A_check_still_waiting_does_not_show_on_the_new_day()
    {
        var clock = new Clock { Now = DateTimeOffset.UtcNow };
        var (till, _) = await OpenAsync("T38", clock);
        await till.Sync.RunAsync();
        State = NetworkState.Slow;
        till.Cash.CountedCash = "5";
        var check = till.Cash.CheckCommand.ExecuteAsync(null);

        clock.Pass(TimeSpan.FromDays(1));
        till.Cash.OpenCommand.Execute(null);
        await check;

        AssertCleared(till.Cash);
    }

    private static void AssertCleared(CashViewModel cash)
    {
        Assert.Equal("", cash.CountedCash);
        Assert.Equal("Count the cash, without the float.", cash.Message);
        Assert.Empty(cash.Clues);
    }
}
