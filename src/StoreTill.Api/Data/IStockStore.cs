namespace StoreTill.Api.Data;

/// <summary>One item of a count, with the time it was counted, in UTC.</summary>
public record CountLine(string Barcode, int Quantity, DateTime CountedAt);
public record DeliveryLine(string Barcode, int Quantity);

/// <summary>An item whose number may be wrong, and why.</summary>
public record Recount(string Barcode, string Why);

public interface IStockStore
{
    /// <summary>False, and nothing changes, if this form was already saved.</summary>
    Task<bool> CountAsync(Guid formId, string store, IReadOnlyCollection<CountLine> lines, string who);

    /// <summary>False, and nothing changes, if this form or the store's delivery note was already booked in.</summary>
    Task<bool> DeliverAsync(Guid formId, string store, string note, DateTime arrivedAt, IReadOnlyCollection<DeliveryLine> lines, string who);

    /// <summary>Counted items below zero, or with a refund since the count that stock couldn't take in.</summary>
    Task<List<Recount>> ToRecountAsync(string store, CancellationToken cancel = default);
}
