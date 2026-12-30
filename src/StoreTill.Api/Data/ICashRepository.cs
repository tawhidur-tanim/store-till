using StoreTill.Core;

namespace StoreTill.Api.Data;

public interface ICashRepository
{
    Task<IEnumerable<TillTotals>> DayAsync(string store, DateOnly day, CancellationToken cancel = default);
    Task<IEnumerable<CashClue>> CluesAsync(string store, DateOnly day, int till, decimal difference, CancellationToken cancel = default);
    Task CountAsync(string store, DateOnly day, int till, CashCount count);
}
