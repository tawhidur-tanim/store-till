using StoreTill.Core;

namespace StoreTill.Api.Data;

public interface ISaleStore
{
    Task<IEnumerable<Product>> ProductsAsync();
    Task<List<SaleReply>> SaveSalesAsync(IReadOnlyCollection<Sale> sales);
    Task KeepRefusedAsync(string store, int till, IEnumerable<(Sale Sale, string Reason)> refused);
}
