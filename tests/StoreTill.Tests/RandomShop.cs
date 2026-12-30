using StoreTill.Api.Data;
using StoreTill.Core;

namespace StoreTill.Tests;

// Counts, deliveries, sales and refunds for one shop, saved in no particular order.
public class RandomShop
{
    private readonly List<(string Item, int Quantity, DateTime At)> _counts = [];
    private readonly List<(string Item, int Quantity, DateTime At)> _changes = [];

    public static async Task<RandomShop> SaveAsync(SqlServer sql, string store, Random random, string[] items, int steps, Func<DateTime> time)
    {
        var shop = new RandomShop();
        var stock = new StockRepository(sql.Db);
        var sales = new SaleRepository(sql.Db);
        var refunds = new RefundRepository(sql.Db);
        var sold = new List<Sale>();
        for (var step = 0; step < steps; step++)
        {
            var item = items[random.Next(items.Length)];
            switch (random.Next(8))
            {
                case 0:
                    var count = (item, random.Next(100), time());
                    shop._counts.Add(count);
                    await stock.CountAsync(Guid.NewGuid(), store, [new(item, count.Item2, count.Item3)], "Sam");
                    break;
                case 1:
                    var delivery = (item, 1 + random.Next(20), time());
                    shop._changes.Add(delivery);
                    await stock.DeliverAsync(Guid.NewGuid(), store, $"{step}", delivery.Item3, [new(item, delivery.Item2)], "Sam");
                    break;
                case 2 when sold.Count > 0:
                    var sale = sold[random.Next(sold.Count)];
                    var back = random.Next(2) == 0;
                    var at = time();
                    var refund = sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, new DateTimeOffset(at, TimeSpan.Zero)) with { Restock = back };
                    if ((await refunds.SaveRefundAsync(refund)).Result == SaleResult.Stored && back)
                        shop._changes.Add((sale.Lines[0].Barcode, 1, at));
                    break;
                default:
                    var made = Make.Sale(store, quantity: 1 + random.Next(3), barcode: item, at: new DateTimeOffset(time(), TimeSpan.Zero));
                    sold.Add(made);
                    await sales.SaveSalesAsync([made]);
                    shop._changes.Add((item, -made.Lines[0].Quantity, made.SoldAt.UtcDateTime));
                    break;
            }
        }
        return shop;
    }

    // The last count of the item and what moved since, up to a time. Null if it wasn't counted by then.
    public long? OnHand(string item, Func<DateTime, bool> byThen)
    {
        var counts = _counts.Where(c => c.Item == item && byThen(c.At)).OrderBy(c => c.At).ToList();
        if (counts.Count == 0)
            return null;
        var last = counts[^1];
        return last.Quantity + _changes.Where(c => c.Item == item && c.At > last.At && byThen(c.At)).Sum(c => c.Quantity);
    }
}
