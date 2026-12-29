using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Api.Data;
using StoreTill.Core;

namespace StoreTill.Tests;

/// <summary>Stock on hand. The rules are in docs/spec.md. Each test has its own shop.</summary>
public class StockTests(SqlServer sql)
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private StockStore Stock => new(sql.Db);

    private static DateTime Ago(int minutes) => DateTime.UtcNow.AddMinutes(-minutes);

    private static Sale Sale(string store, int quantity, string barcode = "1", DateTime? at = null)
    {
        var soldAt = new DateTimeOffset(at ?? DateTime.UtcNow, TimeSpan.Zero);
        return new(Guid.NewGuid(), store, 1, DateOnly.FromDateTime(soldAt.DateTime), soldAt, PaymentMethod.Cash,
            quantity * 2m, [new SaleLine(barcode, "Item", quantity, 2m)]);
    }

    private Task<bool> CountAsync(string store, int quantity, DateTime? at = null, string barcode = "1") =>
        Stock.CountAsync(Guid.NewGuid(), store, [new CountLine(barcode, quantity, at ?? Ago(60))], "Sam");

    private async Task<long?> OnHandAsync(string store, string barcode = "1")
    {
        await using var db = new SqlConnection(sql.ConnectionString);
        return await db.QuerySingleOrDefaultAsync<long?>("select quantity from dbo.stock where store = @store and barcode = @barcode", new { store, barcode });
    }

    [Fact]
    public async Task A_count_or_delivery_sent_twice_changes_stock_once()
    {
        var count = Guid.NewGuid();
        var delivery = Guid.NewGuid();
        CountLine[] counted = [new("1", 10, Ago(60))];
        DeliveryLine[] delivered = [new("1", 5)];

        Assert.True(await Stock.CountAsync(count, "K1", counted, "Sam"));
        Assert.True(await Stock.DeliverAsync(delivery, "K1", "DN-1", Ago(30), delivered, "Sam"));
        Assert.False(await Stock.CountAsync(count, "K1", counted, "Sam"));
        Assert.False(await Stock.DeliverAsync(delivery, "K1", "DN-1", Ago(30), delivered, "Sam"));
        // The same note typed into a new form.
        Assert.False(await Stock.DeliverAsync(Guid.NewGuid(), "K1", "DN-1", Ago(30), delivered, "Sam"));
        Assert.Equal(15, await OnHandAsync("K1"));

        // Another store can have a note with that number.
        Assert.True(await Stock.DeliverAsync(Guid.NewGuid(), "K2", "DN-1", Ago(30), delivered, "Sam"));
        Assert.Null(await OnHandAsync("K2"));
    }

    [Fact]
    public async Task A_sale_sent_twice_comes_off_once_and_stock_can_go_below_zero()
    {
        await CountAsync("K5", 3);
        var sales = new[] { Sale("K5", 2), Sale("K5", 2), Sale("K5", 1, "2") };
        var store = new SaleStore(sql.Db);

        await store.SaveSalesAsync(sales);
        await store.SaveSalesAsync(sales);
        await store.SaveSalesAsync([sales[0]]);

        Assert.Equal(-1, await OnHandAsync("K5"));
        // Not counted yet, so there is still no number.
        Assert.Null(await OnHandAsync("K5", "2"));
    }

    [Fact]
    public async Task A_sale_from_before_the_count_changes_nothing_even_if_it_arrives_late()
    {
        var counted = Ago(60);
        await CountAsync("K6", 10, counted);
        var store = new SaleStore(sql.Db);

        // Sold before the count, or at the same moment, so the count already saw it gone.
        await store.SaveSalesAsync([Sale("K6", 1, at: counted.AddMinutes(-1)), Sale("K6", 1, at: counted)]);
        Assert.Equal(10, await OnHandAsync("K6"));

        await store.SaveSalesAsync([Sale("K6", 1, at: counted.AddSeconds(1))]);
        Assert.Equal(9, await OnHandAsync("K6"));
    }

    [Fact]
    public async Task A_till_with_a_fast_clock_is_judged_by_when_head_office_received_the_sale()
    {
        await CountAsync("K7", 10);
        // The count is given a time half an hour from now. The till's clock is an hour fast, so only head office's
        // time shows that the sale reached us before it.
        await using (var db = new SqlConnection(sql.ConnectionString))
            await db.ExecuteAsync("update dbo.stock set counted_at = dateadd(minute, 30, sysutcdatetime()) where store = 'K7'");

        await new SaleStore(sql.Db).SaveSalesAsync([Sale("K7", 1, at: Ago(-60))]);

        Assert.Equal(10, await OnHandAsync("K7"));
    }

    [Fact]
    public async Task Stock_too_big_for_a_small_number_does_not_stop_later_sales()
    {
        await CountAsync("K10", 1);
        await using (var db = new SqlConnection(sql.ConnectionString))
            await db.ExecuteAsync("update dbo.stock set quantity = -2147483648 where store = 'K10'");

        await new SaleStore(sql.Db).SaveSalesAsync([Sale("K10", 1)]);

        Assert.Equal(-2147483649L, await OnHandAsync("K10"));
    }

    [Fact]
    public async Task Two_tills_selling_the_last_one_at_once_are_both_counted()
    {
        await CountAsync("K8", 1);
        var store = new SaleStore(sql.Db);

        await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => store.SaveSalesAsync([Sale("K8", 1)]), Cancel)));

        Assert.Equal(-1, await OnHandAsync("K8"));
    }

    [Fact]
    public async Task A_sale_picked_to_end_a_deadlock_is_tried_again_and_comes_off_once()
    {
        await CountAsync("K9", 10);
        var sale = Sale("K9", 1);
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.OpenAsync(Cancel);
        await db.ExecuteAsync("set deadlock_priority high");
        Task<List<SaleReply>> saving;
        await using (var other = await db.BeginTransactionAsync(Cancel))
        {
            // The save writes the sale, then waits for this row. Reading its sale now is a deadlock.
            await db.ExecuteAsync("update dbo.stock set quantity = quantity where store = 'K9'", transaction: other);
            saving = new SaleStore(sql.Db).SaveSalesAsync([sale]);
            await Task.Delay(1000, Cancel);
            await db.ExecuteAsync("select count(*) from dbo.sales with (readcommittedlock) where id = @Id", new { sale.Id }, other);
            await other.CommitAsync(Cancel);
        }

        Assert.Equal(SaleResult.Stored, (await saving).Single().Result);
        Assert.Equal(9, await OnHandAsync("K9"));
    }

    private static Sale Refund(Sale sale, bool? restock, DateTime? at = null) =>
        sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, new DateTimeOffset(at ?? DateTime.UtcNow, TimeSpan.Zero)) with { Restock = restock };

    [Fact]
    public async Task Only_a_refund_that_goes_back_on_the_shelf_adds_stock()
    {
        await CountAsync("K11", 10);
        var sale = Sale("K11", 3);
        await new SaleStore(sql.Db).SaveSalesAsync([sale]);
        var refunds = new RefundStore(sql.Db);
        var back = Refund(sale, true);

        await refunds.SaveRefundsAsync([back]);
        await refunds.SaveRefundsAsync([back]);
        Assert.Equal(8, await OnHandAsync("K11"));
        await refunds.SaveRefundAsync(Refund(sale, false));
        Assert.Equal(8, await OnHandAsync("K11"));
        Assert.Empty(await Stock.ToRecountAsync("K11"));

        // A till that doesn't ask yet.
        await refunds.SaveRefundAsync(Refund(sale, null));
        Assert.Equal(8, await OnHandAsync("K11"));
        Assert.Equal([new Recount("1", "A refund did not say if the item went back on the shelf")], await Stock.ToRecountAsync("K11"));
    }

    [Fact]
    public async Task A_refused_refund_is_only_listed_if_it_could_have_changed_the_stock()
    {
        await CountAsync("K17", 10);
        await CountAsync("K17", 10, barcode: "2");
        var refunds = new RefundStore(sql.Db);

        // Neither sale has arrived.
        await refunds.SaveRefundAsync(Refund(Sale("K17", 1), false));
        await refunds.SaveRefundAsync(Refund(Sale("K17", 1, "2"), null));

        Assert.Equal(["2"], (await Stock.ToRecountAsync("K17")).Select(r => r.Barcode));
    }

    [Fact]
    public async Task A_refund_accepted_later_counts_from_when_it_first_arrived()
    {
        await CountAsync("K12", 10);
        await CountAsync("K12", 10, barcode: "2");
        var sale = Sale("K12", 1);
        var later = Sale("K12", 1, "2");
        var refunds = new RefundStore(sql.Db);
        var refund = Refund(sale, true);
        // This till's clock is an hour fast, so only the time it arrived shows the count came after it.
        var second = Refund(later, true, Ago(-60));

        // The sales haven't arrived, so neither can be accepted yet.
        Assert.Equal(SaleResult.KeptAsException, (await refunds.SaveRefundAsync(refund)).Result);
        await refunds.SaveRefundAsync(second);
        Assert.Equal(10, await OnHandAsync("K12"));
        Assert.Equal(["1", "2"], (await Stock.ToRecountAsync("K12")).Select(r => r.Barcode));

        // Item 2 is counted again, which covers its refund.
        await CountAsync("K12", 10, DateTime.UtcNow, "2");
        await new SaleStore(sql.Db).SaveSalesAsync([sale, later]);
        await refunds.SaveRefundAsync(refund);
        await refunds.SaveRefundAsync(second);
        await refunds.SaveRefundAsync(refund);

        Assert.Equal(10, await OnHandAsync("K12"));
        Assert.Equal(10, await OnHandAsync("K12", "2"));
        Assert.Empty(await Stock.ToRecountAsync("K12"));
    }

    [Fact]
    public async Task Sales_and_stock_changes_wait_for_the_shops_lock_and_give_up_after_five_seconds()
    {
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.OpenAsync(Cancel);
        await using var transaction = await db.BeginTransactionAsync(Cancel);
        await db.ExecuteAsync("exec sp_getapplock @Resource = 'store-K3', @LockMode = 'Exclusive'", transaction: transaction);

        // The store code is in small letters, and the lock is still the same one.
        await Assert.ThrowsAsync<StoreBusyException>(() => new SaleStore(sql.Db).SaveSalesAsync([Sale("k3", 1)]));
        await Assert.ThrowsAsync<StoreBusyException>(() => CountAsync("K3", 1));
        // Another shop isn't held up.
        await new SaleStore(sql.Db).SaveSalesAsync([Sale("K4", 1)]);
    }
}
