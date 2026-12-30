using Microsoft.Data.Sqlite;
using StoreTill.Client;
using StoreTill.Core;

namespace StoreTill.Tests;

public sealed class TillSaleTests(SqlServer sql) : TillTestBase(sql)
{
    [Fact]
    public async Task A_typed_name_shows_matches_to_press()
    {
        var (till, sales) = await OpenAsync("T49");
        sales.ReplaceProducts([new(TShirt, "White T-shirt", 8m), new("5000000000024", "Slim jeans", 28m)]);
        till.ShowTilesCommand.Execute(null);
        Assert.Equal(["Slim jeans", "White T-shirt"], till.Tiles.Select(p => p.Name));

        till.Barcode = "shirt";
        var shirt = Assert.Single(till.Tiles);
        till.ScanCommand.Execute(null);
        Assert.Equal(("shirt", "Press an item to add it."), (till.Barcode, till.Message));

        sales.ReplaceProducts([new(TShirt, "White T-shirt", 9m), new("5000000000024", "Slim jeans", 28m)]);
        till.PressCommand.Execute(shirt);
        Assert.Equal(("", 9m), (till.Barcode, till.Total));
        Assert.Equal(2, till.Tiles.Count);

        till.Tiles.Clear();
        till.Barcode = "500000000002";
        till.Barcode = "5000000000024";
        Assert.Empty(till.Tiles);
        till.ScanCommand.Execute(null);
        Assert.Equal(37m, till.Total);
    }

    [Fact]
    public async Task A_name_half_typed_does_not_block_a_scan()
    {
        var (till, sales) = await OpenAsync("T51");
        sales.ReplaceProducts([new(TShirt, "White T-shirt", 8m), new("5000000000024", "Slim jeans", 28m)]);
        till.ShowTilesCommand.Execute(null);

        till.Tiles.Clear();
        till.Barcode = "s";
        Assert.Empty(till.Tiles);

        till.Barcode = "shi";
        till.Barcode = "shi5000000000024";
        till.ScanCommand.Execute(null);

        Assert.Equal(("", 28m), (till.Barcode, till.Total));
        Assert.Equal(2, till.Tiles.Count);

        sales.ReplaceProducts([new("12345678", "Belt", 9m)]);
        till.Barcode = "zz9900012345678";
        till.ScanCommand.Execute(null);

        Assert.Equal(("zz9900012345678 is not in the product list.", 28m), (till.Message, till.Total));
    }

    [Fact]
    public async Task An_unknown_barcode_or_empty_basket_is_no_sale()
    {
        var (till, _) = await OpenAsync("T5");
        await till.Sync.RunAsync();

        till.Barcode = "999";
        till.ScanCommand.Execute(null);

        Assert.Equal("999 is not in the product list.", till.Message);
        Assert.Empty(till.Lines);
        Assert.False(till.PayCommand.CanExecute(PaymentMethod.Cash));
    }

    [Fact]
    public async Task A_full_sale_says_so()
    {
        var (till, sales) = await OpenAsync("T37");
        sales.ReplaceProducts(Enumerable.Range(1, 201).Select(i => new Product($"{i}", "Socks", 1m)));

        for (var i = 1; i <= 201; i++)
        {
            till.Barcode = $"{i}";
            till.ScanCommand.Execute(null);
        }

        Assert.Equal("This sale is full. Take payment, then start a new one.", till.Message);
        Assert.Equal(200, till.Lines.Count);
    }

    [Fact]
    public async Task A_wrong_clock_stops_sales_and_refunds()
    {
        var clock = new Clock { Now = DateTimeOffset.UtcNow };
        var (till, sales) = await OpenAsync("T29", clock);
        await till.Sync.RunAsync();
        await SellAsync(till);
        clock.Now = new DateTimeOffset(2019, 12, 31, 12, 0, 0, TimeSpan.Zero);

        await SellAsync(till);
        Assert.Equal("The clock is wrong. Set the date and time before selling.", till.Message);
        Assert.Single(till.Lines);

        till.Refunds.LoadCommand.Execute(null);
        till.Refunds.SelectedSale = Assert.Single(till.Refunds.Sales);
        till.Refunds.SelectedItem = till.Refunds.SelectedSale.Left[0];
        till.Refunds.BackOnShelf = true;
        (till.Refunds.ManagerNumber, till.Refunds.ManagerPin) = ("102", "222222");
        await till.Refunds.RefundCommand.ExecuteAsync(PaymentMethod.Cash);
        Assert.Equal("The clock is wrong. Set the date and time before refunding.", till.Refunds.Message);
        Assert.Equal(1, sales.Last()!.Receipt);
    }

    [Fact]
    public async Task A_broken_disk_is_reported_and_the_basket_is_kept()
    {
        var (till, _) = await OpenAsync("T15");
        await till.Sync.RunAsync();
        till.Barcode = TShirt;
        till.ScanCommand.Execute(null);
        using (var db = new SqliteConnection($"Data Source={TillFile}"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "drop table sales";
            command.ExecuteNonQuery();
        }

        await till.PayCommand.ExecuteAsync(PaymentMethod.Cash);
        await till.Sync.RunAsync();
        till.Refunds.LoadCommand.Execute(null);

        Assert.Equal("This till could not save the sale. Do not take payment.", till.Message);
        Assert.Single(till.Lines);
        Assert.Equal("This till can't use its disk. Call support.", till.Sync.Status);
        Assert.Equal("This till can't read its sales. Call support.", till.Refunds.Message);
        till.PrintAgainCommand.Execute(null);
        Assert.Equal("This till can't read its sales. Call support.", till.Message);
    }
}
