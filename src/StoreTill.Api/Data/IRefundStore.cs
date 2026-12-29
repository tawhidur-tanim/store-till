using StoreTill.Core;

namespace StoreTill.Api.Data;

public interface IRefundStore
{
    /// <summary>One answer for each refund, in the same order.</summary>
    Task<List<SaleReply>> SaveRefundsAsync(IReadOnlyCollection<Sale> refunds);
}
