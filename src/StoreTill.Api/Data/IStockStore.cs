namespace StoreTill.Api.Data;

/// <summary>One item of a count, with the time it was counted, in UTC.</summary>
public record CountLine(string Barcode, int Quantity, DateTime CountedAt);
public record DeliveryLine(string Barcode, int Quantity);

public interface IStockStore
{
    /// <summary>False, and nothing changes, if this form was already saved.</summary>
    Task<bool> CountAsync(Guid formId, string store, IReadOnlyCollection<CountLine> lines, string who);

    /// <summary>False, and nothing changes, if this form or the store's delivery note was already booked in.</summary>
    Task<bool> DeliverAsync(Guid formId, string store, string note, DateTime arrivedAt, IReadOnlyCollection<DeliveryLine> lines, string who);
}
