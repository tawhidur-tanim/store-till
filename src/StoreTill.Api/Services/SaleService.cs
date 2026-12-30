using StoreTill.Api.Data;
using StoreTill.Core;

namespace StoreTill.Api.Services;

public class SaleService(ISaleRepository sales, IRefundRepository refunds)
{
    public async Task<List<SaleReply>> UploadAsync(string store, int till, IReadOnlyCollection<Sale> batch)
    {
        var replies = new List<SaleReply>();
        var good = new List<Sale>();
        foreach (var sale in batch)
        {
            var problem = sale.Store == store && sale.Till == till ? SaleRules.Check(sale) : "It is from another till.";
            if (problem is null)
                good.Add(sale);
            else
                replies.Add(new SaleReply(sale.Id, SaleResult.Invalid, problem));
        }

        // Sales first, as a refund can be in the same batch.
        replies.AddRange(await sales.SaveSalesAsync(good.Where(s => s.RefundOf is null).ToList()));
        replies.AddRange(await refunds.SaveRefundsAsync(good.Where(s => s.RefundOf is not null).ToList()));
        var refused = replies.Where(r => r.IsRefused).ToList();
        if (refused.Count > 0)
            await sales.NoteRefusedAsync(store, till, refused.Select(r => (batch.Single(s => s.Id == r.Id), r.Problem ?? SaleRules.UsedId)));
        return replies;
    }
}
