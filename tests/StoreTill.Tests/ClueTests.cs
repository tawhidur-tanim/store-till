using System.Net.Http.Json;
using StoreTill.Core;

namespace StoreTill.Tests;

public class ClueTests(SqlServer sql)
{
    private static readonly DateOnly Day = new(2026, 12, 24);
    private static readonly DateTimeOffset Noon = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
    private readonly HttpClient _api = sql.Client();

    private static Sale NewSale(string store, PaymentMethod payment, decimal price, int minute) =>
        new(Guid.NewGuid(), store, 1, Day, Noon.AddMinutes(minute), payment, price, [new SaleLine("1", "Jeans", 1, price)]);

    private static Sale RefundOf(Sale sale, PaymentMethod payment) =>
        sale.Refund(sale.Lines[0], 1, payment, Noon.AddHours(1));

    private async Task<List<CashClue>> CluesAsync(string store, decimal counted, params Sale[] sales)
    {
        var cancel = TestContext.Current.CancellationToken;
        (await _api.PostAsJsonAsync("sales", sales, cancel)).EnsureSuccessStatusCode();
        (await _api.PutAsJsonAsync($"banking/{store}/2026-12-24/1", new CashCount(counted, "Sam"), cancel)).EnsureSuccessStatusCode();
        return (await _api.GetFromJsonAsync<List<CashClue>>($"banking/{store}/2026-12-24/1/clues", SqlServer.Json, cancel))!;
    }

    [Fact]
    public async Task Short_by_a_cash_sale()
    {
        var clue = Assert.Single(await CluesAsync("C1", 14.50m,
            NewSale("C1", PaymentMethod.Cash, 28m, 0), NewSale("C1", PaymentMethod.Cash, 14.50m, 5), NewSale("C1", PaymentMethod.Card, 28m, 9)));

        Assert.Equal(new CashClue(ClueKind.CashShouldBeCard, 28m, Noon, "1 x Jeans"), clue);
    }

    [Fact]
    public async Task Over_by_a_card_sale() =>
        Assert.Equal(ClueKind.CardShouldBeCash, Assert.Single(await CluesAsync("C2", 28m, NewSale("C2", PaymentMethod.Card, 28m, 0))).Kind);

    [Fact]
    public async Task Short_by_a_card_refund_paid_in_cash()
    {
        var sale = NewSale("C3", PaymentMethod.Card, 28m, 0);
        var clue = Assert.Single(await CluesAsync("C3", 12m,
            sale, NewSale("C3", PaymentMethod.Cash, 40m, 1), RefundOf(sale, PaymentMethod.Card)));

        Assert.Equal((ClueKind.CardShouldBeCash, -28m), (clue.Kind, clue.Amount));
    }

    [Fact]
    public async Task Over_by_a_cash_refund_that_went_to_a_card()
    {
        var sale = NewSale("C4", PaymentMethod.Cash, 28m, 0);
        var clue = Assert.Single(await CluesAsync("C4", 28m, sale, RefundOf(sale, PaymentMethod.Cash)));

        Assert.Equal((ClueKind.CashShouldBeCard, -28m), (clue.Kind, clue.Amount));
    }

    [Fact]
    public async Task The_same_cash_sale_a_minute_later_comes_first()
    {
        var clues = await CluesAsync("C5", 56m,
            NewSale("C5", PaymentMethod.Cash, 28m, 0), NewSale("C5", PaymentMethod.Cash, 28m, 30), NewSale("C5", PaymentMethod.Cash, 28m, 31));

        Assert.Equal([ClueKind.EnteredTwice, ClueKind.CashShouldBeCard, ClueKind.CashShouldBeCard], clues.Select(c => c.Kind));
        Assert.Equal(Noon.AddMinutes(31), clues[0].SoldAt);
    }

    [Fact]
    public async Task Nothing_to_explain_when_the_cash_matches() =>
        Assert.Empty(await CluesAsync("C6", 28m, NewSale("C6", PaymentMethod.Cash, 28m, 0)));

    [Theory]
    [InlineData(152.40, 125.40, new[] { ClueKind.DigitsSwapped })]
    [InlineData(152.40, 142.40, new[] { ClueKind.OneNote })]
    [InlineData(152.40, 157.40, new[] { ClueKind.OneNote })]
    [InlineData(152.40, 152.04, new[] { ClueKind.DigitsSwapped })]
    [InlineData(152.40, 149.40, new ClueKind[0])]
    [InlineData(152.40, 251.40, new ClueKind[0])]
    [InlineData(99.00, 101.00, new ClueKind[0])]
    public void Mistakes_in_the_count(decimal expected, decimal counted, ClueKind[] kinds) =>
        Assert.Equal(kinds, CountMistakes.Find(expected, counted).Select(c => c.Kind));
}
