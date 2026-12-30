namespace StoreTill.Api.Data;

public record CountLine(string Barcode, int Quantity, DateTime CountedAt);
public record DeliveryLine(string Barcode, int Quantity);

public record Recount(string Barcode, string Why);

public interface IStockRepository
{
    Task<bool> CountAsync(Guid formId, string store, IReadOnlyCollection<CountLine> lines, string who);

    Task<bool> DeliverAsync(Guid formId, string store, string note, DateTime arrivedAt, IReadOnlyCollection<DeliveryLine> lines, string who);

    Task<List<Recount>> ToRecountAsync(string store, CancellationToken cancel = default);
}
