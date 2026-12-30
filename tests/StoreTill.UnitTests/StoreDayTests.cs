using StoreTill.Api.Support;
using StoreTill.Core;

namespace StoreTill.UnitTests;

public class StoreDayTests
{
    private static readonly DateOnly Day = new(2026, 6, 30);
    private static readonly DateTime Seen = new(2026, 6, 30, 12, 0, 0, DateTimeKind.Utc);

    private static TillRow Till(int till, string? problem = null, int waiting = 0, DateTime? seen = null) =>
        new("0116", till, problem, seen ?? Seen, "1.0.0", waiting, 0);

    private static TillTotals Totals(int till, decimal cash, decimal? counted, bool soldSince = false) =>
        new(till, 1, cash, 0m, counted, counted is null ? null : "Sam", soldSince);

    [Fact]
    public void Every_till_is_listed_whether_it_reported_or_sold()
    {
        var day = new StoreDay(Day, [Till(2)], [Totals(1, 8m, null)]);

        Assert.Equal([1, 2], day.Tills);
        Assert.Null(day.Totals(2));
    }

    [Theory]
    [InlineData(null, 0, false)]
    [InlineData("Sales waiting", 3, true)]
    [InlineData("Not heard from", 0, true)]
    public void A_till_is_behind_while_it_may_have_sales_to_send(string? problem, int waiting, bool behind) =>
        Assert.Equal(behind, new StoreDay(Day, [Till(1, problem, waiting)], []).Behind());

    [Fact]
    public void A_counted_till_with_nothing_waiting_is_not_behind()
    {
        var day = new StoreDay(Day, [Till(1, "Not heard from")], [Totals(1, 8m, 8m)]);

        Assert.False(day.Behind(1));
    }

    [Fact]
    public void A_blocked_till_stops_counting_as_behind_two_days_later()
    {
        List<TillRow> status = [Till(1, "Blocked")];

        Assert.True(new StoreDay(Day.AddDays(1), status, []).Behind(1));
        Assert.False(new StoreDay(Day.AddDays(2), status, []).Behind(1));
    }

    [Fact]
    public void What_a_till_reports_now_says_nothing_about_long_ago()
    {
        List<TillRow> status = [Till(1, "Sales waiting", 3)];

        Assert.Equal("Sales waiting, 3 waiting", new StoreDay(Day.AddDays(-1), status, []).Problems(1));
        Assert.Equal("", new StoreDay(Day.AddDays(-2), status, []).Problems(1));
        Assert.False(new StoreDay(Day.AddDays(-2), status, []).Behind(1));
    }

    [Theory]
    [InlineData(8, 8, false, "Matches")]
    [InlineData(8, 10, false, "£2.00 over")]
    [InlineData(28, 20, false, "£8.00 short")]
    [InlineData(8, 8, true, TillTotals.CountAgain)]
    [InlineData(8, null, false, "Not counted yet")]
    public void A_tills_difference_is_put_in_words(int cash, int? counted, bool soldSince, string words)
    {
        var total = Totals(1, cash, counted, soldSince);

        Assert.Equal(words, new StoreDay(Day, [], [total]).Difference(total));
    }

    [Fact]
    public void The_shop_is_only_added_up_once_every_till_is_counted()
    {
        Assert.Equal((28m, "£3.00 short"), new StoreDay(Day, [], [Totals(1, 8m, 10m), Totals(2, 23m, 18m)]).Total());
        Assert.Equal((null, "Not all counted"), new StoreDay(Day, [], [Totals(1, 8m, 8m), Totals(2, 8m, null)]).Total());
        Assert.Equal((null, "Not all counted"), new StoreDay(Day, [], [Totals(1, 8m, 8m, soldSince: true)]).Total());
        Assert.Equal((null, "Not all sales are in"), new StoreDay(Day, [Till(1, "Sales waiting", 1)], [Totals(1, 8m, null)]).Total());
        Assert.Equal((null, ""), new StoreDay(Day, [], []).Total());
    }
}
