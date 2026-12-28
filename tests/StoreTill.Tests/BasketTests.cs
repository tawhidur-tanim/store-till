using StoreTill.Core;

namespace StoreTill.Tests;

public class BasketTests
{
    private static readonly Product Socks = new("1", "Socks", 7.99m);

    [Fact]
    public void Scanning_an_item_twice_makes_one_line()
    {
        var basket = new Basket();
        basket.Add(Socks);
        basket.Add(Socks);

        var line = Assert.Single(basket.Lines);
        Assert.Equal(2, line.Quantity);
        Assert.Equal(15.98m, basket.Total);
    }

    [Fact]
    public void A_price_change_during_a_sale_does_not_change_items_already_scanned()
    {
        var basket = new Basket();
        basket.Add(Socks);
        basket.Add(Socks with { Price = 5m });

        Assert.Equal(2, basket.Lines.Count);
        Assert.Equal(12.99m, basket.Total);
    }

    [Fact]
    public void Removing_takes_one_away_and_then_the_line()
    {
        var basket = new Basket();
        basket.Add(Socks);
        basket.Add(Socks);

        basket.RemoveOne(basket.Lines[0]);
        Assert.Equal(1, basket.Lines[0].Quantity);
        basket.RemoveOne(basket.Lines[0]);
        Assert.Empty(basket.Lines);
    }

    [Fact]
    public void A_sale_has_no_more_lines_than_head_office_takes()
    {
        var basket = new Basket();
        for (var i = 1; i <= 201; i++)
            basket.Add(Socks with { Barcode = $"{i}" });
        Assert.Equal(200, basket.Lines.Count);

        basket.Add(Socks);
        Assert.Equal(2, basket.Lines[0].Quantity);
    }

    [Fact]
    public void The_trading_day_is_the_date_in_the_store_not_in_UTC()
    {
        var basket = new Basket();
        basket.Add(Socks);

        // Half past midnight in British Summer Time is still the day before in UTC.
        var sale = basket.ToSale("0116", 1, PaymentMethod.Card, new DateTimeOffset(2026, 7, 2, 0, 30, 0, TimeSpan.FromHours(1)));

        Assert.Equal(new DateOnly(2026, 7, 2), sale.TradingDay);
        Assert.Equal(TimeSpan.Zero, sale.SoldAt.Offset);
        Assert.Equal(1, sale.SoldAt.Day);
    }
}
