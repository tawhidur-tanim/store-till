using StoreTill.Client;
using StoreTill.Core;

namespace StoreTill.UnitTests;

public class RefundViewModelTests
{
    private readonly FakeTill _fake = new();
    private RefundViewModel Refunds => _fake.Till.Refunds;

    private async Task<int> RefundAsync(StaffMember manager, string pin)
    {
        await _fake.SellAsync();
        Refunds.LoadCommand.Execute(null);
        Refunds.SelectedSale = Refunds.Sales[0];
        Refunds.SelectedItem = Refunds.SelectedSale.Left[0];
        Refunds.BackOnShelf = true;
        Refunds.ManagerNumber = $"{manager.Number}";
        Refunds.ManagerPin = pin;
        await Refunds.RefundCommand.ExecuteAsync(PaymentMethod.Cash);
        return _fake.Sales.Saved.Count(s => s.RefundOf is not null);
    }

    [Fact]
    public async Task A_managers_wrong_PIN_refunds_nothing()
    {
        Assert.Equal(0, await RefundAsync(FakeSales.Alex, "000000"));
        Assert.Equal("That number and PIN don't match.", Refunds.Message);
        Assert.Equal("", Refunds.ManagerPin);
    }

    [Fact]
    public async Task A_refund_waits_until_the_item_is_said_to_be_back_or_damaged()
    {
        await _fake.SellAsync();
        Refunds.LoadCommand.Execute(null);
        Refunds.SelectedSale = Refunds.Sales[0];
        Refunds.SelectedItem = Refunds.SelectedSale.Left[0];
        (Refunds.ManagerNumber, Refunds.ManagerPin) = ("102", "222222");

        await Refunds.RefundCommand.ExecuteAsync(PaymentMethod.Cash);
        Assert.Equal("Choose whether the item is going back on the shelf or is damaged.", Refunds.Message);
        Assert.DoesNotContain(_fake.Sales.Saved, s => s.RefundOf is not null);

        Refunds.Damaged = true;
        await Refunds.RefundCommand.ExecuteAsync(PaymentMethod.Cash);
        Assert.False(_fake.Sales.Saved.Single(s => s.RefundOf is not null).Restock);
        // The next refund is asked about again.
        Assert.False(Refunds.Damaged);
    }

    [Fact]
    public async Task Picking_another_sale_forgets_the_item_and_the_choice()
    {
        await _fake.SellAsync();
        await _fake.SellAsync();
        Refunds.LoadCommand.Execute(null);
        Refunds.SelectedSale = Refunds.Sales[0];
        Refunds.SelectedItem = Refunds.SelectedSale.Left[0];
        Refunds.Damaged = true;

        Refunds.SelectedSale = Refunds.Sales[1];

        Assert.Null(Refunds.SelectedItem);
        Assert.False(Refunds.BackOnShelf);
        Assert.False(Refunds.Damaged);
    }

    [Fact]
    public async Task A_cashier_cannot_approve_a_refund()
    {
        Assert.Equal(0, await RefundAsync(FakeSales.Sam, "111111"));
        Assert.Equal("Sam is not a manager.", Refunds.Message);
    }

    [Fact]
    public async Task A_refund_that_cannot_be_saved_must_not_be_paid_out()
    {
        await _fake.SellAsync();
        Refunds.LoadCommand.Execute(null);
        Refunds.SelectedSale = Refunds.Sales[0];
        Refunds.SelectedItem = Refunds.SelectedSale.Left[0];
        Refunds.BackOnShelf = true;
        (Refunds.ManagerNumber, Refunds.ManagerPin) = ("102", "222222");
        _fake.Sales.CannotSave = true;

        await Refunds.RefundCommand.ExecuteAsync(PaymentMethod.Cash);

        Assert.Equal("This till could not save the refund. Do not pay it out.", Refunds.Message);
    }

    [Fact]
    public async Task A_broken_printer_is_mentioned_after_the_refund()
    {
        _fake.Printer.Works = false;

        Assert.Equal(1, await RefundAsync(FakeSales.Alex, "222222"));
        Assert.Equal("Refunded White T-shirt, £8.00 by cash. The receipt did not print.", Refunds.Message);
    }
}
