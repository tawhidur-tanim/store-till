using StoreTill.Core;

namespace StoreTill.Load;

/// <summary>Makes up sales. The same seed always gives the same amounts, though the ids differ.</summary>
public class Shop(int seed)
{
    public const int Stores = 500;
    public const int TillsPerStore = 5;

    public static readonly List<Product> Products = MakeProducts();
    private readonly Random _random = new(seed);

    public static string StoreCode(int number) => number.ToString("0000");

    public List<Sale> Day(string store, int till, DateOnly day, int count)
    {
        var opens = new DateTimeOffset(day.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero);
        var minutes = Enumerable.Range(0, count).Select(_ => _random.NextDouble() * 600).Order().ToList();
        var sales = new List<Sale>(count);
        foreach (var minute in minutes)
        {
            var at = opens.AddMinutes(minute);
            var payment = _random.NextDouble() < 0.2 ? PaymentMethod.Cash : PaymentMethod.Card;
            // About 1 in 30 is a refund of something sold on this till today.
            if (sales.Count > 0 && _random.Next(30) == 0 && sales[_random.Next(sales.Count)] is { RefundOf: null } earlier
                && earlier.LeftToRefund(sales) is [var line, ..])
                // Most go back on the shelf and the rest are damaged.
                sales.Add(earlier.Refund(line, till, earlier.Payment, at) with { Restock = sales.Count % 4 != 0 });
            else
                sales.Add(NewSale(store, till, day, at, payment));
        }
        return sales;
    }

    private Sale NewSale(string store, int till, DateOnly day, DateTimeOffset at, PaymentMethod payment)
    {
        var lines = Enumerable.Range(0, 1 + _random.Next(3))
            .Select(_ => Products[_random.Next(Products.Count)])
            .DistinctBy(p => p.Barcode)
            .Select(p => new SaleLine(p.Barcode, p.Name, _random.Next(8) == 0 ? 2 : 1, p.Price))
            .ToList();
        return new Sale(Guid.NewGuid(), store, till, day, at, payment, lines.Sum(l => l.LineTotal), lines);
    }

    private static List<Product> MakeProducts()
    {
        string[] colours = ["Black", "White", "Navy", "Grey", "Green", "Red", "Blue", "Cream", "Pink", "Brown"];
        string[] items = ["T-shirt", "jeans", "scarf", "socks", "towel", "jumper", "coat", "dress", "shirt", "shorts",
            "skirt", "hoodie", "cushion", "duvet set", "boots", "trainers", "belt", "hat", "gloves", "pyjamas"];
        decimal[] pence = [0m, 0.50m, 0.99m];
        var random = new Random(1);
        return (from colour in colours
                from item in items
                select new { colour, item })
            // 59 so they can't be mistaken for the demo products, which start with 50.
            .Select((x, i) => new Product($"59{i:00000000000}", $"{x.colour} {x.item}", random.Next(4, 90) + pence[random.Next(3)]))
            .ToList();
    }
}
