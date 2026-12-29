using StoreTill.Core;

namespace StoreTill.UnitTests;

public class TillViewModelTests
{
    private readonly FakeTill _fake = new();

    [Fact]
    public async Task A_sale_that_cannot_be_saved_keeps_the_basket_and_takes_no_money()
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
    public void A_wrong_PIN_does_not_sign_in_and_five_lock_the_number_for_a_while()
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
}
