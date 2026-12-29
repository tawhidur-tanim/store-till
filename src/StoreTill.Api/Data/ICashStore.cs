using StoreTill.Core;

namespace StoreTill.Api.Data;

public interface ICashStore
{
    Task<IEnumerable<TillTotals>> DayAsync(string store, DateOnly day);
    Task<IEnumerable<CashClue>> CluesAsync(string store, DateOnly day, int till, decimal difference);
    Task CountAsync(string store, DateOnly day, int till, CashCount count);
}
