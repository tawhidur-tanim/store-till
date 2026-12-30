using StoreTill.Api;
using StoreTill.Api.Data;
using StoreTill.Api.Services;
using StoreTill.Core;

namespace StoreTill.UnitTests;

public class SaleServiceTests
{
    private readonly FakeSaleRepository _sales = new();
    private SaleService Service => new(_sales, _sales);

    private static Sale Sale(int till = 1) => new(Guid.NewGuid(), "0116", till, DateOnly.FromDateTime(DateTime.UtcNow), DateTimeOffset.UtcNow,
        PaymentMethod.Cash, 8m, [new SaleLine("1", "T-shirt", 1, 8m)]);

    private static Sale Refund(Sale of) => of.Refund(of.Lines[0], of.Till, PaymentMethod.Cash, DateTimeOffset.UtcNow);

    [Fact]
    public async Task Another_tills_sale_is_refused_and_noted()
    {
        var mine = Sale();
        var theirs = Sale(till: 2);

        var replies = await Service.UploadAsync("0116", 1, [theirs, mine]);

        Assert.Equal(SaleResult.Invalid, replies.Single(r => r.Id == theirs.Id).Result);
        Assert.Equal(mine, Assert.Single(_sales.Saved));
        Assert.Equal((theirs, "It is from another till."), Assert.Single(_sales.Refused));
    }

    [Fact]
    public async Task Sales_are_saved_before_refunds()
    {
        var sale = Sale();
        var refund = Refund(sale);

        await Service.UploadAsync("0116", 1, [refund, sale]);

        Assert.Equal([sale, refund], _sales.Saved);
    }

    [Fact]
    public async Task Only_refused_sales_are_noted()
    {
        var sale = Sale();
        var refund = Refund(sale);
        var clash = Sale();
        _sales.Result = s => s.Id == clash.Id ? SaleResult.DifferentSale : s.RefundOf is null ? SaleResult.Stored : SaleResult.NotAccepted;

        await Service.UploadAsync("0116", 1, [sale, refund, clash]);

        Assert.Equal((clash, SaleRules.UsedId), Assert.Single(_sales.Refused));
    }

    [Fact]
    public async Task A_busy_store_is_not_noted_as_refused()
    {
        _sales.Busy = true;

        await Assert.ThrowsAsync<StoreBusyException>(() => Service.UploadAsync("0116", 1, [Refund(Sale()), Sale(till: 2)]));

        Assert.Empty(_sales.Refused);
    }
}
