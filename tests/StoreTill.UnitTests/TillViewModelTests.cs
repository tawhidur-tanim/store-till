using StoreTill.Client;
using StoreTill.Core;

namespace StoreTill.UnitTests;

public class TillViewModelTests
{
    private readonly FakeTill _fake = new();

    [Fact]
    public async Task A_failed_save_takes_no_money()
    {
        _fake.Sales.CannotSave = true;

        await _fake.SellAsync();

        Assert.Equal("This till could not save the sale. Do not take payment.", _fake.Till.Message);
        Assert.Single(_fake.Till.Lines);
    }

    [Fact]
    public async Task A_broken_printer_does_not_undo_the_sale()
    {
        _fake.Printer.Works = false;

        await _fake.SellAsync();

        Assert.Equal("Paid £8.00 by cash. The receipt did not print.", _fake.Till.Message);
        var sale = Assert.Single(_fake.Sales.Saved);
        Assert.Equal(FakeSales.Sam.Number, sale.SoldBy);
        Assert.Empty(_fake.Till.Lines);
    }

    [Fact]
    public void Five_wrong_PINs_lock_the_number_for_a_while()
    {
        _fake.Till.SignOutCommand.Execute(null);
        for (var i = 0; i < 5; i++)
            _fake.SignIn(FakeSales.Sam, "000000");

        _fake.SignIn(FakeSales.Sam, "111111");
        Assert.True(_fake.Till.SignIn.SignedOut);
        Assert.Equal("Too many wrong PINs. Wait five minutes.", _fake.Till.SignIn.Message);

        _fake.Clock.Pass(TimeSpan.FromMinutes(6));
        _fake.SignIn(FakeSales.Sam, "111111");
        Assert.True(_fake.Till.SignIn.SignedIn);
    }

    [Fact]
    public async Task Signing_out_clears_the_refund_message()
    {
        await _fake.SellAsync();
        _fake.Till.Refunds.Message = "Refunded White T-shirt.";
        _fake.Till.Cash.CountedCash = "8";

        _fake.Till.SignOutCommand.Execute(null);

        Assert.Equal("Choose the sale, then the item.", _fake.Till.Refunds.Message);
        Assert.Equal("", _fake.Till.Cash.CountedCash);
    }

    [Fact]
    public void Rows_are_read_out_in_plain_words()
    {
        var sale = new Sale(Guid.NewGuid(), "0116", 1, new DateOnly(2026, 12, 29), default, PaymentMethod.Cash, 8m, []);

        Assert.Equal("29 Dec 10:00, Cash, £8.00", new RefundableSale(sale, "29 Dec 10:00", "Cash", 8m, []).ToString());
        Assert.Equal("£8.00, Why", new ClueRow("", "£8.00", "", "Why").ToString());
    }

    [Fact]
    public void The_added_item_is_the_one_shown()
    {
        SaleLine? added = null;
        _fake.Till.Added += line => added = line;

        _fake.Till.Barcode = FakeSales.Shirt.Barcode;
        _fake.Till.ScanCommand.Execute(null);

        Assert.Equal(Assert.Single(_fake.Till.Lines), added);
        Assert.Equal("1 x White T-shirt, £8.00 each", added?.ToString());
    }

    [Fact]
    public void After_a_price_change_the_right_line_is_shown()
    {
        SaleLine? added = null;
        _fake.Till.Added += line => added = line;

        foreach (var price in new[] { 8m, 9m, 8m })
        {
            _fake.Sales.ShirtPrice = price;
            _fake.Till.Barcode = FakeSales.Shirt.Barcode;
            _fake.Till.ScanCommand.Execute(null);
        }

        Assert.Equal((2, 8m), (added?.Quantity, added?.UnitPrice));
    }
}
