using StoreTill.Core;

namespace StoreTill.Client;

/// <summary>What the till asks of head office once it has its key.</summary>
public interface IHeadOffice
{
    Task PingAsync();
    Task SendStatusAsync(DateTimeOffset time);
    Task UploadAsync();
    Task RefreshProductsAsync();
    Task RefreshStaffAsync();
    Task<TillTotals> CountCashAsync(DateOnly day, int till, CashCount count);
    Task<List<CashClue>> CluesAsync(DateOnly day);
}
