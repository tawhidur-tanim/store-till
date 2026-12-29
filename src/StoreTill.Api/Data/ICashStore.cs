using StoreTill.Core;

namespace StoreTill.Api.Data;

public interface ICashStore
{
    Task<IEnumerable<TillTotals>> DayAsync(string store, DateOnly day);
    Task<List<CashClue>> ExplainAsync(string store, DateOnly day, TillTotals? totals);
    Task CountAsync(string store, DateOnly day, int till, CashCount count);
}
