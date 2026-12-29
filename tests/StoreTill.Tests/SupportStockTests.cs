using System.Net;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;
using StoreTill.Api.Data;
using StoreTill.Api.Support;
using StoreTill.Core;

namespace StoreTill.Tests;

public partial class SupportTests
{
    // Two of the demo products.
    private const string Shirt = "5000000000017", Jeans = "5000000000024";

    private StockStore Stock => new(sql.Db);

    private static DateTime Ago(int minutes) => DateTime.UtcNow.AddMinutes(-minutes);

    private static Sale Sold(string store, int quantity, string barcode, DateTime at)
    {
        var soldAt = new DateTimeOffset(at, TimeSpan.Zero);
        return new(Guid.NewGuid(), store, 1, DateOnly.FromDateTime(at), soldAt, PaymentMethod.Cash,
            quantity * 8m, [new SaleLine(barcode, "Item", quantity, 8m)]);
    }

    private static async Task<string> TextAsync(HttpClient browser, string page) =>
        Regex.Replace(WebUtility.HtmlDecode(await browser.GetStringAsync(page, Cancel)), @"\s+", " ");

    [Fact]
    public async Task The_stock_page_lists_items_to_count_again_first()
    {
        await sql.KeyAsync("P1", 1);
        var support = await SignInAsync("Support");
        var page = await TextAsync(support, "/support/stores/P1/stock");
        Assert.Contains("Not counted yet", page);
        Assert.DoesNotContain("warn", page);

        await Stock.CountAsync(Guid.NewGuid(), "P1", [new(Shirt, 1, Ago(60)), new(Jeans, 7, Ago(60))], "Sam");
        await new SaleStore(sql.Db).SaveSalesAsync([Sold("P1", 3, Shirt, Ago(30))]);

        page = await TextAsync(support, "/support/stores/P1/stock");
        Assert.Contains("<strong class=\"warn\">-2</strong>", page);
        Assert.Contains("Below zero", page);
        Assert.Contains(", Sam</td>", page);
        Assert.True(page.IndexOf("White T-shirt") < page.IndexOf("Ankle socks"));

        page = await TextAsync(support, "/support/stores/P1/stock?q=jeans");
        Assert.Contains("Slim jeans", page);
        Assert.DoesNotContain("White T-shirt", page);
        Assert.Contains("Slim jeans", await TextAsync(support, $"/support/stores/P1/stock?q={Jeans}"));
        Assert.Contains("No items match.", await TextAsync(support, "/support/stores/P1/stock?q=%25"));
        Assert.Contains("There are no tills in store P2.", await TextAsync(support, "/support/stores/P2/stock"));
        Assert.Contains("There is no such item", await TextAsync(support, "/support/stores/P1/stock/123"));
        page = await TextAsync(support, $"/support/stores/P1/stock/{Shirt}");
        Assert.Contains("-2</strong> on hand", page);
        Assert.Contains("Count it again: the number is below zero.", page);

        var menu = await support.GetAsync("/support/stock?store=P1", Cancel);
        Assert.Equal("/support/stores/P1/stock", menu.Headers.Location!.OriginalString.Replace("https://localhost", ""));
    }

    [Fact]
    public async Task An_items_history_ends_on_the_number_in_stock()
    {
        var sales = new SaleStore(sql.Db);
        var refunds = new RefundStore(sql.Db);
        var report = new StockReport(sql.Db, Stock);
        var today = UkTime.Today;
        for (var seed = 1; seed <= 8; seed++)
        {
            var random = new Random(seed);
            var store = $"H{seed}";
            // Some of it from before the 30 days shown.
            DateTime Time() => Ago(random.Next(1, 45 * 24 * 60));
            var sold = new List<Sale>();
            var changes = new List<(DateTime At, int Quantity)>();
            var counts = new List<(DateTime At, int Quantity)>();
            for (var step = 0; step < 80; step++)
            {
                switch (random.Next(8))
                {
                    case 0:
                        counts.Add((Time(), random.Next(100)));
                        await Stock.CountAsync(Guid.NewGuid(), store, [new(Shirt, counts[^1].Quantity, counts[^1].At)], "Sam");
                        break;
                    case 1:
                        changes.Add((Time(), 1 + random.Next(20)));
                        await Stock.DeliverAsync(Guid.NewGuid(), store, $"{step}", changes[^1].At, [new(Shirt, changes[^1].Quantity)], "Sam");
                        break;
                    case 2 when sold.Count > 0:
                        var sale = sold[random.Next(sold.Count)];
                        var back = random.Next(2) == 0;
                        var at = Time();
                        var refund = sale.Refund(sale.Lines[0], 1, PaymentMethod.Cash, new DateTimeOffset(at, TimeSpan.Zero)) with { Restock = back };
                        if ((await refunds.SaveRefundAsync(refund)).Result == SaleResult.Stored && back)
                            changes.Add((at, 1));
                        break;
                    default:
                        sold.Add(Sold(store, 1 + random.Next(3), Shirt, Time()));
                        await sales.SaveSalesAsync([sold[^1]]);
                        changes.Add((sold[^1].SoldAt.UtcDateTime, -sold[^1].Lines[0].Quantity));
                        break;
                }
            }

            var days = await report.HistoryAsync(store, Shirt, today);

            Assert.Equal(StockReport.HistoryDays, days.Count);
            var kept = Assert.Single(await report.ItemsAsync(store, [Shirt])).OnHand;
            Assert.Equal(kept, days[0].OnHand);
            foreach (var day in days)
            {
                // Added up by hand: the last count by that evening, and what came after it until then.
                bool ByThen(DateTime at) => DateOnly.FromDateTime(at.ToUk()) <= day.Day;
                var last = counts.Where(c => ByThen(c.At)).OrderBy(c => c.At).Cast<(DateTime At, int Quantity)?>().LastOrDefault();
                long? expected = last is not { } count ? null : count.Quantity + changes.Where(c => c.At > count.At && ByThen(c.At)).Sum(c => c.Quantity);
                Assert.Equal((seed, day.Day, expected), (seed, day.Day, day.OnHand));
            }
        }
    }
}
