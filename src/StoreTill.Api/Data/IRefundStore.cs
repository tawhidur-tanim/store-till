using StoreTill.Core;

namespace StoreTill.Api.Data;

public interface IRefundStore
{
    Task<List<SaleReply>> SaveRefundsAsync(IReadOnlyCollection<Sale> refunds);
}
