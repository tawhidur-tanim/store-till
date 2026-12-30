using StoreTill.Core;

namespace StoreTill.Api.Data;

public interface ISaleRepository
{
    Task<IEnumerable<Product>> ProductsAsync(CancellationToken cancel = default);
    Task<List<SaleReply>> SaveSalesAsync(IReadOnlyCollection<Sale> sales);
    Task NoteRefusedAsync(string store, int till, IEnumerable<(Sale Sale, string Reason)> refused);
}
