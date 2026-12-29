using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Api.Data;
using StoreTill.Core;

namespace StoreTill.Tests;

/// <summary>The daily totals, which the reports read instead of every sale.</summary>
public partial class DailyTotalsTests(SqlServer sql)
{
    private static readonly DateOnly Day = new(2026, 12, 24);
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static Sale Sale(string store, string barcode, int quantity, decimal price = 8m, DateOnly? day = null) =>
        new(Guid.NewGuid(), store, 1, day ?? Day, DateTimeOffset.UtcNow, PaymentMethod.Cash, quantity * price, [new SaleLine(barcode, "Item", quantity, price)]);

    private async Task<List<(string Barcode, long Quantity, decimal Amount)>> TotalsAsync(string store)
    {
        await using var db = new SqlConnection(sql.ConnectionString);
        return (await db.QueryAsync<(string, long, decimal)>(
            "select barcode, quantity, amount from dbo.daily_items where store = @store order by trading_day, barcode", new { store })).ToList();
    }

    [Fact]
    public async Task A_sale_sent_twice_is_counted_once()
    {
        var store = new SaleStore(sql.Db);
        var sales = new[] { Sale("D1", "1", 2), Sale("D1", "1", 1), Sale("D1", "2", 1, 5m) };

        await store.SaveSalesAsync(sales);
        await store.SaveSalesAsync(sales);
        await store.SaveSalesAsync([sales[0], Sale("D1", "2", 3, 5m)]);

        Assert.Equal([("1", 3L, 24m), ("2", 4L, 20m)], await TotalsAsync("D1"));
    }

    [Fact]
    public async Task A_refund_comes_off_once_and_one_that_is_not_accepted_does_not()
    {
        var sale = Sale("D2", "1", 2);
        await new SaleStore(sql.Db).SaveSalesAsync([sale]);
        var refunds = new RefundStore(sql.Db);
        var refund = sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, sale.SoldAt) with { TradingDay = Day };

        await refunds.SaveRefundAsync(refund);
        await refunds.SaveRefundAsync(refund);
        Assert.Equal([("1", 1L, 8m)], await TotalsAsync("D2"));

        await refunds.SaveRefundAsync(refund with { Id = Guid.NewGuid() });
        var tooMany = await refunds.SaveRefundAsync(refund with { Id = Guid.NewGuid() });

        Assert.Equal(SaleResult.KeptAsException, tooMany.Result);
        Assert.Equal([("1", 0L, 0m)], await TotalsAsync("D2"));
    }

    [Fact]
    public async Task A_total_too_big_for_a_small_number_does_not_stop_later_sales()
    {
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.ExecuteAsync("insert into dbo.daily_items values ('D5', '2026-12-24', '1', 2147483647, 8)");

        await new SaleStore(sql.Db).SaveSalesAsync([Sale("D5", "1", 1)]);

        Assert.Equal([("1", 2147483648L, 16m)], await TotalsAsync("D5"));
    }

    [Fact]
    public async Task Refunds_sent_together_are_each_checked_against_the_ones_before()
    {
        var sale = Sale("D6", "1", 2);
        await new SaleStore(sql.Db).SaveSalesAsync([sale]);
        var refund = sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, sale.SoldAt) with { TradingDay = Day };

        var replies = await new RefundStore(sql.Db).SaveRefundsAsync(
            [refund, refund with { Id = Guid.NewGuid() }, refund with { Id = Guid.NewGuid() }]);

        Assert.Equal([SaleResult.Stored, SaleResult.Stored, SaleResult.KeptAsException], replies.Select(r => r.Result));
        Assert.Equal([("1", 0L, 0m)], await TotalsAsync("D6"));
    }

    [Fact]
    public async Task Tills_selling_something_for_the_first_time_together_are_all_counted()
    {
        var store = new SaleStore(sql.Db);
        // Each sale has the same 50 items, none of them sold before, so the eight tills all try to make the same rows.
        for (var round = 0; round < 10; round++)
        {
            var lines = Enumerable.Range(0, 50).Select(i => new SaleLine($"{round * 100 + i}", "Item", 1, 8m)).ToList();
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => store.SaveSalesAsync(
                [Sale("D3", "1", 1) with { Total = 400m, Lines = lines }]), Cancel)));
        }

        var totals = await TotalsAsync("D3");
        Assert.Equal(500, totals.Count);
        Assert.All(totals, t => Assert.Equal((8L, 64m), (t.Quantity, t.Amount)));
    }
}
