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

    private async Task<int?> OnHandAsync(string store, string barcode = "1")
    {
        await using var db = new SqlConnection(sql.ConnectionString);
        return await db.QuerySingleOrDefaultAsync<int?>("select quantity from dbo.stock where store = @store and barcode = @barcode", new { store, barcode });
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
