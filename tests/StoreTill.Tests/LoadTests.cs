using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Api;
using StoreTill.Api.Data;
using StoreTill.Api.Support;
using StoreTill.Core;
using StoreTill.Load;

namespace StoreTill.Tests;

/// <summary>The load tool drops keys while it works, so these run by themselves.</summary>
[Collection(typeof(Alone))]
public class LoadTests(SqlServer sql)
{
    [Fact]
    public async Task Timing_receipts_without_any_history_says_so()
    {
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.ExecuteAsync("drop table if exists dbo.planted_mistakes");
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
    public async Task Filling_the_totals_again_gives_the_same_and_sales_wait_while_a_day_is_added()
    {
        var cancel = TestContext.Current.CancellationToken;
        var store = new SaleStore(sql.Db);
        var totals = new DailyTotals(sql.Db);
        var day = new DateOnly(2021, 7, 1);
        Sale Sale(string code, string item) => new(Guid.NewGuid(), code, 1, day, DateTimeOffset.UtcNow, PaymentMethod.Card, 2m, [new SaleLine(item, "Item", 1, 2m)]);
        await store.SaveSalesAsync([Sale("F1", "1"), Sale("F1", "1"), Sale("F1", "2")]);
        await using var db = new SqlConnection(sql.ConnectionString);
        async Task<List<(string, long, decimal)>> TotalsAsync() => (await db.QueryAsync<(string, long, decimal)>(
            "select store, quantity, amount from dbo.daily_items where store in ('F1', 'F2') and trading_day = '2021-07-01' order by store, barcode")).ToList();
        await db.ExecuteAsync("delete from dbo.daily_items where store = 'F1'");

        await totals.FillAsync();
        await totals.FillAsync();
        Assert.Equal([("F1", 2L, 4m), ("F1", 1L, 2m)], await TotalsAsync());

        await db.OpenAsync(cancel);
        var transaction = await db.BeginTransactionAsync(cancel);
        await DailyTotals.FillDayAsync(db, transaction, day.ToDateTime(default));
        var selling = store.SaveSalesAsync([Sale("F2", "1")]);
        await Task.Delay(500, cancel);
        Assert.False(selling.IsCompleted);
        await transaction.CommitAsync(cancel);
        await selling;

        Assert.Equal([("F1", 2L, 4m), ("F1", 1L, 2m), ("F2", 1L, 2m)], await TotalsAsync());
    }

    [Fact]
    public async Task A_stores_first_sale_of_a_day_can_arrive_while_that_day_is_being_added_up()
    {
        var cancel = TestContext.Current.CancellationToken;
        await using var saving = new SqlConnection(sql.ConnectionString);
        await saving.OpenAsync(cancel);
        // Enough totals that SQL Server reads the sales first and looks each store up, as it would on a real database.
        await saving.ExecuteAsync("""
            insert into dbo.daily_items (store, trading_day, barcode, quantity, amount)
            select 'FILLER', '2021-07-03', concat('', row_number() over (order by (select null))), 1, 1
            from sys.all_columns as a cross join (values (1), (2), (3), (4), (5), (6), (7), (8), (9), (10)) as b (n)
            """);
        var sale = await saving.BeginTransactionAsync(cancel);
        var id = Guid.NewGuid();
        // What saving a sale does, held open before it is committed.
        await saving.ExecuteAsync("""
            insert into dbo.sales (id, store, till, trading_day, sold_at, payment, total) values (@id, 'F3', 1, '2021-07-02', '2021-07-02T10:00:00', 'Card', 2);
            insert into dbo.sale_lines (trading_day, sale_id, line_number, barcode, name, quantity, unit_price) values ('2021-07-02', @id, 1, '1', 'Item', 1, 2);
            insert into dbo.daily_items (store, trading_day, barcode, quantity, amount) values ('F3', '2021-07-02', '1', 1, 2);
            """, new { id }, sale);
        await using var filling = new SqlConnection(sql.ConnectionString);
        await filling.OpenAsync(cancel);
        var fill = await filling.BeginTransactionAsync(cancel);

        var filled = DailyTotals.FillDayAsync(filling, fill, new DateTime(2021, 7, 2));
        await Task.Delay(1000, cancel);
        await sale.CommitAsync(cancel);
        await filled;
        await fill.CommitAsync(cancel);

        Assert.Equal(1, await saving.ExecuteScalarAsync<long>("select sum(quantity) from dbo.daily_items where store = 'F3'"));
    }

    [Fact]
    public async Task The_load_tools_products_have_their_own_barcodes()
    {
        await new History(sql.ConnectionString).LoadAsync(new DateOnly(2021, 5, 1), 1, 1);

        var names = (await new SaleStore(sql.Db).ProductsAsync(TestContext.Current.CancellationToken)).ToDictionary(p => p.Barcode, p => p.Name);

        Assert.All(Shop.Products, p => Assert.Equal(p.Name, names[p.Barcode]));
    }

    [Fact]
    public async Task History_tills_can_be_opened_without_filling_the_problem_list()
    {
        var history = new History(sql.ConnectionString);
        var report = new TillReport(sql.Db);
        await history.LoadAsync(new DateOnly(2021, 4, 1), 1, 1);
        // Like a database loaded before the tool added its tills.
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.ExecuteAsync("delete from dbo.tills where store like '0[0-5][0-9][0-9]' and key_hash is null and code_hash is null");
        var before = await report.CountAsync(null, TestContext.Current.CancellationToken);

        await history.LoadAsync(new DateOnly(2021, 4, 1), 1, 1);

        Assert.Equal("Not set up", (await report.TillAsync("0500", 5, TestContext.Current.CancellationToken))!.Problem);
        Assert.Equal(before, await report.CountAsync(null, TestContext.Current.CancellationToken));
        // A till somebody made a code for is still waiting to be set up.
        await sql.Tills.NewCodeAsync("0500", 5, "test");
        Assert.Equal(before + 1, await report.CountAsync(null, TestContext.Current.CancellationToken));
    }
}
