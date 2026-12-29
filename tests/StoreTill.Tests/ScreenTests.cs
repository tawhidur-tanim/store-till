using System.Diagnostics;
using Microsoft.Data.Sqlite;
using StoreTill.Client;
using StoreTill.Core;

namespace StoreTill.Tests;

/// <summary>What the till's screen needs that doesn't need head office.</summary>
public sealed class ScreenTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory().FullName;

    [Fact]
    public void Light_or_dark_is_remembered()
    {
        var file = Path.Combine(_folder, "theme.txt");
        var theme = new ThemeViewModel(file);
        Assert.False(theme.Dark);

        theme.ToggleCommand.Execute(null);

        Assert.True(new ThemeViewModel(file).Dark);
        theme.ToggleCommand.Execute(null);
        Assert.False(new ThemeViewModel(file).Dark);
    }

    [Fact]
    public void The_tiles_are_the_best_sellers_of_the_last_month_then_the_rest_by_name()
    {
        var sales = Till(new("1", "Anorak", 30m), new("2", "Belt", 9m), new("3", "Coat", 60m), new("4", "Dress", 25m));
        var today = new DateOnly(2026, 6, 30);
        Sale Sold(string barcode, int quantity, int daysAgo = 0) => new(Guid.NewGuid(), "0116", 1, today.AddDays(-daysAgo),
            DateTimeOffset.UtcNow, PaymentMethod.Cash, quantity, [new SaleLine(barcode, "x", quantity, 1m)]);
        var refund = Sold("2", 50) with { RefundOf = Guid.NewGuid() };
        sales.SaveAll([Sold("4", 3), Sold("3", 1), Sold("3", 4, daysAgo: 30), Sold("2", 9, daysAgo: 31), refund]);

        var tiles = sales.BestSellers(today.AddDays(-30), 3);

        Assert.Equal(["Coat", "Dress", "Anorak"], tiles.Select(p => p.Name));
    }

    [Fact]
    public void Finding_the_best_sellers_stays_quick_when_thousands_of_products_have_sold()
    {
        var sales = Till([.. Enumerable.Range(1, 20000).Select(n => new Product($"{n}", $"Item {n:00000}", 1m))]);
        var today = new DateOnly(2026, 6, 30);
        sales.SaveAll(Enumerable.Range(0, 5000).Select(s => new Sale(Guid.NewGuid(), "0116", 1, today, DateTimeOffset.UtcNow, PaymentMethod.Cash, 3m,
            [.. Enumerable.Range(1, 3).Select(l => new SaleLine($"{s * 3 + l}", "x", 1, 1m))])));
        sales.Save(new Sale(Guid.NewGuid(), "0116", 1, today, DateTimeOffset.UtcNow, PaymentMethod.Cash, 9m, [new SaleLine("19000", "x", 9, 1m)]));

        var clock = Stopwatch.StartNew();
        var tiles = sales.BestSellers(today.AddDays(-30), 16);

        // Takes well under a tenth of a second. Looking through everything sold once for each product took several.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"Took {clock.Elapsed}.");
        Assert.Equal(["Item 19000", "Item 00004"], tiles.Take(2).Select(p => p.Name));
        Assert.Equal(16, tiles.Count);
    }

    [Fact]
    public void A_search_finds_part_of_a_name_and_takes_signs_as_they_are()
    {
        var sales = Till([
            .. Enumerable.Range(1, 2000).Select(n => new Product($"{n}", $"Sock {n:0000}", 1m)),
            new("a", "100% wool hat", 12m), new("b", "1000 piece puzzle", 8m), new("c", "Pre_wash", 3m), new("d", "Prewash", 3m),
            new("e", @"A\B cable", 2m)]);
        IEnumerable<string> Found(string part) => sales.Search(part, 16).Select(p => p.Name);

        Assert.Equal(16, Found("sock").Count());
        Assert.Equal("Sock 0001", Found("SOCK").First());
        Assert.Equal(["100% wool hat"], Found("0%"));
        Assert.Equal(["Pre_wash"], Found("e_w"));
        Assert.Equal([@"A\B cable"], Found(@"a\b"));
    }

    private LocalSales Till(params Product[] products)
    {
        var sales = new LocalSales(Path.Combine(_folder, "till.db"));
        sales.ReplaceProducts(products);
        return sales;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }
}
