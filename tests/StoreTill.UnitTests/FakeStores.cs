using StoreTill.Api;
using StoreTill.Api.Data;
using StoreTill.Core;

namespace StoreTill.UnitTests;

// Head office's stores, held in memory.

public class FakeSaleStore : ISaleStore, IRefundStore
{
    /// <summary>What was saved, in the order it was saved.</summary>
    public List<Sale> Saved { get; } = [];
    public List<(Sale Sale, string Reason)> Refused { get; } = [];
    public Func<Sale, SaleResult> Result { get; set; } = _ => SaleResult.Stored;
    public bool Busy { get; set; }

    public Task<List<SaleReply>> SaveSalesAsync(IReadOnlyCollection<Sale> sales) => Task.FromResult(sales.Select(Save).ToList());
    public Task<List<SaleReply>> SaveRefundsAsync(IReadOnlyCollection<Sale> refunds) =>
        Busy && refunds.Count > 0 ? throw new StoreBusyException() : Task.FromResult(refunds.Select(Save).ToList());

    public Task KeepRefusedAsync(string store, int till, IEnumerable<(Sale Sale, string Reason)> refused)
    {
        Refused.AddRange(refused);
        return Task.CompletedTask;
    }

    public Task<IEnumerable<Product>> ProductsAsync(CancellationToken cancel = default) => Task.FromResult<IEnumerable<Product>>([]);

    private SaleReply Save(Sale sale)
    {
        Saved.Add(sale);
        return new SaleReply(sale.Id, Result(sale));
    }
}

public class FakeCashStore : ICashStore
{
    public List<TillTotals> Totals { get; } = [];
    public List<CashCount> Counts { get; } = [];

    /// <summary>The difference asked about, if clues were looked for.</summary>
    public decimal? LookedFor { get; private set; }

    public Task<IEnumerable<TillTotals>> DayAsync(string store, DateOnly day, CancellationToken cancel = default) => Task.FromResult<IEnumerable<TillTotals>>(Totals);

    public Task<IEnumerable<CashClue>> CluesAsync(string store, DateOnly day, int till, decimal difference, CancellationToken cancel = default)
    {
        LookedFor = difference;
        return Task.FromResult<IEnumerable<CashClue>>([]);
    }

    public Task CountAsync(string store, DateOnly day, int till, CashCount count)
    {
        Counts.Add(count);
        return Task.CompletedTask;
    }
}
