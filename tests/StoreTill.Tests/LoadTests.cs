using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Api;
using StoreTill.Api.Data;
using StoreTill.Api.Support;
using StoreTill.Core;
using StoreTill.Load;

namespace StoreTill.Tests;

[Collection(typeof(Alone))]
public class LoadTests(SqlServer sql)
{
    [Fact]
    public async Task Timing_receipts_without_any_history_says_so()
    {
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.ExecuteAsync("delete from dbo.cash_counts");
        var missing = new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = "store_till_test_missing" };

        Assert.False(await new Receipts(sql.ConnectionString).RunAsync(1));
        Assert.False(await new Receipts(missing.ConnectionString).RunAsync(1));
    }

    [Fact]
    public async Task A_history_load_that_was_stopped_can_be_run_again()
    {
        var history = new History(sql.ConnectionString);
        await history.LoadAsync(new DateOnly(2021, 3, 1), 1, 1);

        await history.LoadAsync(new DateOnly(2021, 3, 2), 2, 1);

        await using var db = new SqlConnection(sql.ConnectionString);
        var days = await db.QueryAsync<int>("select count(*) from dbo.sales where trading_day in ('2021-03-01', '2021-03-02') group by trading_day");
        Assert.Equal([Shop.Stores * Shop.TillsPerStore, Shop.Stores * Shop.TillsPerStore], days);
    }

    [Fact]
    public async Task The_load_tool_fills_the_daily_totals_too()
    {
        await new History(sql.ConnectionString).LoadAsync(new DateOnly(2021, 6, 1), 1, 2);

        await using var db = new SqlConnection(sql.ConnectionString);
        var (totals, sold) = await db.QuerySingleAsync<(decimal, decimal)>("""
            select (select sum(amount) from dbo.daily_items where trading_day = '2021-06-01'),
                   (select sum(total) from dbo.sales where trading_day = '2021-06-01')
            """);
        Assert.Equal(sold, totals);
    }

    [Fact]
    public async Task The_load_tools_products_have_their_own_barcodes()
    {
        await new History(sql.ConnectionString).LoadAsync(new DateOnly(2021, 5, 1), 1, 1);

        var names = (await new SaleRepository(sql.Db).ProductsAsync(TestContext.Current.CancellationToken)).ToDictionary(p => p.Barcode, p => p.Name);

        Assert.All(Shop.Products, p => Assert.Equal(p.Name, names[p.Barcode]));
    }

    [Fact]
    public async Task History_tills_stay_off_the_problem_list()
    {
        var history = new History(sql.ConnectionString);
        var report = new TillReport(sql.Db);
        await history.LoadAsync(new DateOnly(2021, 4, 1), 1, 1);
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.ExecuteAsync("delete from dbo.tills where store like '0[0-5][0-9][0-9]' and key_hash is null and code_hash is null");
        var before = await report.CountAsync(null, TestContext.Current.CancellationToken);

        await history.LoadAsync(new DateOnly(2021, 4, 1), 1, 1);

        Assert.Equal("Not set up", (await report.TillAsync("0500", 5, TestContext.Current.CancellationToken))!.Problem);
        Assert.Equal(before, await report.CountAsync(null, TestContext.Current.CancellationToken));
        await sql.Tills.NewCodeAsync("0500", 5, "test");
        Assert.Equal(before + 1, await report.CountAsync(null, TestContext.Current.CancellationToken));
    }
}
