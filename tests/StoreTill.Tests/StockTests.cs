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
        await using var db = new SqlConnection(sql.ConnectionString);
        await db.OpenAsync(Cancel);
        // Holds the shop's lock until both tills are waiting for it, so they really are at once.
        await using var held = await db.BeginTransactionAsync(Cancel);
        await db.ExecuteAsync("exec sp_getapplock @Resource = 'store-K8', @LockMode = 'Exclusive'", transaction: held);

        var both = Enumerable.Range(0, 2).Select(_ => store.SaveSalesAsync([Sale("K8", 1)])).ToList();
        await db.UntilBlockingAsync(held, 2);
        await held.CommitAsync(Cancel);
        await Task.WhenAll(both);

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
            await db.UntilBlockingAsync(other);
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
        Assert.Empty(await Stock.ToRecountAsync("K11", Cancel));

        // A till that doesn't ask yet.
        await refunds.SaveRefundAsync(Refund(sale, null));
        Assert.Equal(8, await OnHandAsync("K11"));
        Assert.Equal([new Recount("1", "A refund did not say if the item went back on the shelf")], await Stock.ToRecountAsync("K11", Cancel));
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

        Assert.Equal(["2"], (await Stock.ToRecountAsync("K17", Cancel)).Select(r => r.Barcode));
    }

    [Fact]
    public async Task A_refund_accepted_later_counts_from_when_it_first_arrived()
    {
        await CountAsync("K12", 10);
        await CountAsync("K12", 10, barcode: "2");
        // Not this very moment: SQL Server's clock can be a few milliseconds behind, and pulls a count back to its own time.
        var sale = Sale("K12", 1, at: Ago(1));
        var later = Sale("K12", 1, "2", Ago(1));
        var refunds = new RefundStore(sql.Db);
        var refund = Refund(sale, true);
        // This till's clock is an hour fast, so only the time it arrived shows the count came after it.
        var second = Refund(later, true, Ago(-60));

        // The sales haven't arrived, so neither can be accepted yet.
        Assert.Equal(SaleResult.KeptAsException, (await refunds.SaveRefundAsync(refund)).Result);
        await refunds.SaveRefundAsync(second);
        Assert.Equal(10, await OnHandAsync("K12"));
        Assert.Equal(["1", "2"], (await Stock.ToRecountAsync("K12", Cancel)).Select(r => r.Barcode));

        // Item 2 is counted again, which covers its refund.
        await CountAsync("K12", 10, DateTime.UtcNow, "2");
        await new SaleStore(sql.Db).SaveSalesAsync([sale, later]);
        await refunds.SaveRefundAsync(refund);
        await refunds.SaveRefundAsync(second);
        await refunds.SaveRefundAsync(refund);

        Assert.Equal(10, await OnHandAsync("K12"));
        Assert.Equal(10, await OnHandAsync("K12", "2"));
        Assert.Empty(await Stock.ToRecountAsync("K12", Cancel));
    }

    [Fact]
    public async Task A_count_allows_for_what_happened_after_the_shelf_was_counted()
    {
        var sales = new SaleStore(sql.Db);
        var counted = Ago(60);
        var before = Sale("K13", 4, at: counted.AddMinutes(-5));
        // Sold and delivered after the shelf was counted, and saved before the count was typed in.
        await sales.SaveSalesAsync([before, Sale("K13", 2, at: counted.AddMinutes(5)), Sale("K13", 1, at: counted)]);
        await new RefundStore(sql.Db).SaveRefundsAsync([Refund(before, true), Refund(before, false), Refund(before, true, counted.AddMinutes(-1))]);
        await Stock.DeliverAsync(Guid.NewGuid(), "K13", "DN-1", counted.AddMinutes(10), [new DeliveryLine("1", 20)], "Sam");
        await Stock.DeliverAsync(Guid.NewGuid(), "K13", "DN-2", counted.AddMinutes(-10), [new DeliveryLine("1", 100)], "Sam");

        await CountAsync("K13", 10, counted);

        // 10, less 2 sold since, with 1 back on the shelf and 20 delivered.
        Assert.Equal(29, await OnHandAsync("K13"));
    }

    [Fact]
    public async Task An_older_count_never_replaces_a_newer_one_and_each_item_has_its_own_time()
    {
        var sales = new SaleStore(sql.Db);
        await Stock.CountAsync(Guid.NewGuid(), "K14", [new("1", 10, Ago(30)), new("2", 10, Ago(90))], "Sam");
        await sales.SaveSalesAsync([Sale("K14", 1, "1", Ago(60)), Sale("K14", 1, "2", Ago(60))]);
        Assert.Equal(10, await OnHandAsync("K14", "1"));
        Assert.Equal(9, await OnHandAsync("K14", "2"));

        await Stock.CountAsync(Guid.NewGuid(), "K14", [new("1", 50, Ago(45)), new("2", 50, Ago(45))], "Sam");

        // Item 1 was counted later than that already. Item 2 was sold before this count.
        Assert.Equal(10, await OnHandAsync("K14", "1"));
        Assert.Equal(50, await OnHandAsync("K14", "2"));
    }

    [Fact]
    public async Task A_delivery_from_before_the_count_is_already_in_it()
    {
        var counted = Ago(60);
        await CountAsync("K15", 10, counted);

        await Stock.DeliverAsync(Guid.NewGuid(), "K15", "DN-1", counted, [new DeliveryLine("1", 5)], "Sam");
        await Stock.DeliverAsync(Guid.NewGuid(), "K15", "DN-2", counted.AddSeconds(1), [new DeliveryLine("1", 3)], "Sam");

        Assert.Equal(13, await OnHandAsync("K15"));
    }

    [Fact]
    public async Task A_count_made_while_sales_arrive_loses_none()
    {
        var sales = new SaleStore(sql.Db);
        var counted = DateTime.UtcNow.AddSeconds(-1);
        var selling = Task.Run(async () =>
        {
            for (var i = 0; i < 100; i++)
                await sales.SaveSalesAsync([Sale("K16", 1)]);
        }, Cancel);
        do
            await CountAsync("K16", 1000, counted);
        while (!selling.IsCompleted);
        await selling;

        Assert.Equal(900, await OnHandAsync("K16"));
    }

    [Fact]
    public async Task Stock_is_the_same_whatever_order_sales_refunds_counts_and_deliveries_arrive_in()
    {
        var sales = new SaleStore(sql.Db);
        var refunds = new RefundStore(sql.Db);
        for (var seed = 1; seed <= 8; seed++)
        {
            var random = new Random(seed);
            var store = $"R{seed}";
            var start = Ago(1000);
            DateTime Time() => start.AddMinutes(random.Next(900));
            var sold = new List<Sale>();
            var refunded = new List<Sale>();
            var delivered = new List<(string Item, int Quantity, DateTime At)>();
            var counts = new List<(string Item, int Quantity, DateTime At)>();
            for (var step = 0; step < 60; step++)
            {
                var item = $"{random.Next(3)}";
                switch (random.Next(8))
                {
                    case 0:
                        counts.Add((item, random.Next(100), Time()));
                        await Stock.CountAsync(Guid.NewGuid(), store, [new(item, counts[^1].Quantity, counts[^1].At)], "Sam");
                        break;
                    case 1:
                        delivered.Add((item, 1 + random.Next(20), Time()));
                        await Stock.DeliverAsync(Guid.NewGuid(), store, $"{step}", delivered[^1].At, [new(item, delivered[^1].Quantity)], "Sam");
                        break;
                    case 2 when sold.Count > 0:
                        var sale = sold[random.Next(sold.Count)];
                        var refund = Refund(sale, random.Next(2) == 0, Time());
                        if ((await refunds.SaveRefundAsync(refund)).Result == SaleResult.Stored)
                            refunded.Add(refund);
                        break;
                    default:
                        sold.Add(Sale(store, 1 + random.Next(3), item, Time()));
                        await sales.SaveSalesAsync([sold[^1]]);
                        break;
                }
            }

            foreach (var item in new[] { "0", "1", "2" })
            {
                // Added up by hand from the last count.
                var last = counts.Where(c => c.Item == item).OrderBy(c => c.At).Cast<(string Item, int Quantity, DateTime At)?>().LastOrDefault();
                int? expected = last is not { } count ? null
                    : count.Quantity
                      + delivered.Where(d => d.Item == item && d.At > count.At).Sum(d => d.Quantity)
                      - sold.Concat(refunded.Where(r => r.Restock == true))
                          .Where(s => s.Lines[0].Barcode == item && s.SoldAt.UtcDateTime > count.At)
                          .Sum(s => s.Lines[0].Quantity);
                Assert.Equal((seed, item, (long?)expected), (seed, item, await OnHandAsync(store, item)));
            }
        }
    }

    [Fact]
    public async Task An_item_twice_or_a_time_before_2020_is_refused()
    {
        var old = new DateTime(2019, 12, 31, 0, 0, 0, DateTimeKind.Utc);

        var twice = await Assert.ThrowsAsync<ArgumentException>(() => Stock.CountAsync(Guid.NewGuid(), "K18", [new("1", 1, Ago(1)), new("1", 2, Ago(1))], "Sam"));
        Assert.Equal("Item 1 is there twice.", twice.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => Stock.DeliverAsync(Guid.NewGuid(), "K18", "DN-1", Ago(1), [new("1", 1), new("1", 2)], "Sam"));
        await Assert.ThrowsAsync<ArgumentException>(() => CountAsync("K18", 1, old));
        await Assert.ThrowsAsync<ArgumentException>(() => Stock.DeliverAsync(Guid.NewGuid(), "K18", "DN-2", old, [new("1", 1)], "Sam"));
        Assert.Null(await OnHandAsync("K18"));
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
