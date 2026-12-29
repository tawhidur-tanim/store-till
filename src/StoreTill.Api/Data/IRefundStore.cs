using StoreTill.Core;

namespace StoreTill.Api.Data;

public interface IRefundStore
{
    Task<SaleReply> SaveRefundAsync(Sale refund);
}
