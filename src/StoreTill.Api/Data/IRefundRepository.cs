using StoreTill.Core;

namespace StoreTill.Api.Data;

public interface IRefundRepository
{
    Task<List<SaleReply>> SaveRefundsAsync(IReadOnlyCollection<Sale> refunds);
}
