using StoreTill.Api.Data;
using StoreTill.Core;

namespace StoreTill.Api.Services;

/// <summary>Takes what a till uploads.</summary>
public class SaleService(ISaleStore sales, IRefundStore refunds)
{
    /// <summary>Each sale gets its own answer, so a bad one doesn't hold up the rest.</summary>
    public async Task<List<SaleReply>> UploadAsync(string store, int till, IReadOnlyCollection<Sale> batch)
    {
        var checks = batch.ToLookup(s => s.Store == store && s.Till == till ? SaleRules.Check(s) : "It is from another till.");
        var replies = checks.Where(g => g.Key is not null)
            .SelectMany(g => g.Select(s => new SaleReply(s.Id, SaleResult.Invalid, g.Key))).ToList();
        var good = checks[null].ToList();

        // Sales first, because a refund can be in the same batch as its sale.
        replies.AddRange(await sales.SaveSalesAsync(good.Where(s => s.RefundOf is null).ToList()));
        foreach (var refund in good.Where(s => s.RefundOf is not null))
            replies.Add(await refunds.SaveRefundAsync(refund));
        var refused = replies.Where(r => !r.IsKept).ToList();
        if (refused.Count > 0)
            await sales.KeepRefusedAsync(store, till, refused.Select(r => (batch.Single(s => s.Id == r.Id), r.Problem ?? SaleRules.UsedId)));
        return replies;
    }
}
