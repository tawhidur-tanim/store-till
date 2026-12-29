using StoreTill.Api;
using StoreTill.Api.Data;
using StoreTill.Api.Services;
using StoreTill.Core;

namespace StoreTill.UnitTests;

public class SaleServiceTests
{
    private readonly FakeSaleStore _store = new();
    private SaleService Service => new(_store, _store);

    private static Sale Sale(int till = 1) => new(Guid.NewGuid(), "0116", till, DateOnly.FromDateTime(DateTime.UtcNow), DateTimeOffset.UtcNow,
        PaymentMethod.Cash, 8m, [new SaleLine("1", "T-shirt", 1, 8m)]);

    private static Sale Refund(Sale of) => of.Refund(of.Lines[0], of.Till, PaymentMethod.Cash, DateTimeOffset.UtcNow);

    [Fact]
    public async Task Another_tills_sale_is_refused_and_kept_and_the_rest_are_saved()
    {
        var mine = Sale();
        var theirs = Sale(till: 2);

        var replies = await Service.UploadAsync("0116", 1, [theirs, mine]);

        Assert.Equal(SaleResult.Invalid, replies.Single(r => r.Id == theirs.Id).Result);
        Assert.Equal(mine, Assert.Single(_store.Saved));
        Assert.Equal((theirs, "It is from another till."), Assert.Single(_store.Refused));
    }

    [Fact]
    public async Task Sales_are_saved_before_refunds_whatever_order_they_came_in()
    {
        var sale = Sale();
        var refund = Refund(sale);

        await Service.UploadAsync("0116", 1, [refund, sale]);

        Assert.Equal([sale, refund], _store.Saved);
    }

    [Fact]
    public async Task Only_what_head_office_did_not_keep_is_noted_as_refused()
    {
        var sale = Sale();
        var refund = Refund(sale);
        var clash = Sale();
        _store.Result = s => s.Id == clash.Id ? SaleResult.DifferentSale : s.RefundOf is null ? SaleResult.Stored : SaleResult.KeptAsException;

        await Service.UploadAsync("0116", 1, [sale, refund, clash]);

        Assert.Equal((clash, SaleRules.UsedId), Assert.Single(_store.Refused));
    }

    [Fact]
    public async Task A_busy_store_is_passed_on_and_nothing_is_noted_as_refused()
    {
        _store.Busy = true;

        await Assert.ThrowsAsync<StoreBusyException>(() => Service.UploadAsync("0116", 1, [Refund(Sale()), Sale(till: 2)]));

        Assert.Empty(_store.Refused);
    }
}
