using StoreTill.Api.Data;
using StoreTill.Core;

namespace StoreTill.Api.Services;

public class CashService(ICashRepository cash)
{
    public Task<IEnumerable<TillTotals>> DayAsync(string store, DateOnly day, CancellationToken cancel = default) => cash.DayAsync(store, day, cancel);

    public async Task<bool> CountAsync(string store, DateOnly day, int till, CashCount count)
    {
        if (count.Counted < 0 || !SaleRules.IsMoney(count.Counted) || string.IsNullOrWhiteSpace(count.CountedBy)
            || count.CountedBy.Length > 100 || !Sale.IsSensible(day))
            return false;
        await cash.CountAsync(store, day, till, count);
        return true;
    }

    public async Task<List<CashClue>> ExplainTillAsync(string store, DateOnly day, int till, CancellationToken cancel = default) =>
        await ExplainAsync(store, day, (await cash.DayAsync(store, day, cancel)).SingleOrDefault(t => t.Till == till), cancel);

    public async Task<List<CashClue>> ExplainAsync(string store, DateOnly day, TillTotals? totals, CancellationToken cancel = default)
    {
        if (totals is not { SoldSinceCount: false, Difference: { } difference } || difference == 0)
            return [];
        var clues = await cash.CluesAsync(store, day, totals.Till, difference, cancel);
        return clues.Concat(CountMistakes.Find(totals.Cash, totals.Counted!.Value)).ToList();
    }
}
