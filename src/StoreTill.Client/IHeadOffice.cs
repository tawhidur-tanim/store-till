using StoreTill.Core;

namespace StoreTill.Client;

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
