using StoreTill.Api.Data;
using StoreTill.Core;

namespace StoreTill.Api.Services;

public class SaleService(ISaleStore sales, IRefundStore refunds)
{
    public async Task<List<SaleReply>> UploadAsync(string store, int till, IReadOnlyCollection<Sale> batch)
    {
        var checks = batch.ToLookup(s => s.Store == store && s.Till == till ? SaleRules.Check(s) : "It is from another till.");
        var replies = checks.Where(g => g.Key is not null)
            .SelectMany(g => g.Select(s => new SaleReply(s.Id, SaleResult.Invalid, g.Key))).ToList();
        var good = checks[null].ToList();

        // Sales first, as a refund can be in the same batch.
        replies.AddRange(await sales.SaveSalesAsync(good.Where(s => s.RefundOf is null).ToList()));
        replies.AddRange(await refunds.SaveRefundsAsync(good.Where(s => s.RefundOf is not null).ToList()));
        var refused = replies.Where(r => !r.IsKept).ToList();
        if (refused.Count > 0)
            await sales.KeepRefusedAsync(store, till, refused.Select(r => (batch.Single(s => s.Id == r.Id), r.Problem ?? SaleRules.UsedId)));
        return replies;
    }
}
