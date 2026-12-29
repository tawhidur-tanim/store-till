namespace StoreTill.Core;

public record Product(string Barcode, string Name, decimal Price);

public enum PaymentMethod { Cash, Card }

public record SaleLine(string Barcode, string Name, int Quantity, decimal UnitPrice)
{
    public decimal LineTotal => Quantity * UnitPrice;
}

/// <summary>
/// A finished sale, or a refund when RefundOf is set. A refund has negative quantities.
/// The till creates the Id, so sending the same sale twice can be recognised.
/// TradingDay is the store's own date, so a sale uploaded the next morning still counts for the right day.
/// SoldBy and ApprovedBy are staff numbers. The till fills in Receipt when it saves the sale.
/// On a refund, Restock says the item went back on the shelf and not in the damaged pile. Empty if the till didn't ask.
/// </summary>
public record Sale(
    Guid Id, string Store, int Till, DateOnly TradingDay, DateTimeOffset SoldAt,
    PaymentMethod Payment, decimal Total, IReadOnlyList<SaleLine> Lines, Guid? RefundOf = null,
    int? SoldBy = null, int? ApprovedBy = null, int? Receipt = null, bool? Restock = null)
{
    // Head office refuses anything outside these for good, so the till checks them first.
    public const int MostLines = 200;
    public static bool IsSensible(DateOnly day) => day.Year is >= 2020 and < 2100;

    public Sale Refund(SaleLine line, int till, PaymentMethod payment, DateTimeOffset localTime) =>
        new(Guid.CreateVersion7(), Store, till, DateOnly.FromDateTime(localTime.DateTime), localTime.ToUniversalTime(),
            payment, -line.UnitPrice, [line with { Quantity = -1 }], Id);

    /// <summary>What can still be refunded, after the refunds already made.</summary>
    public List<SaleLine> LeftToRefund(IEnumerable<Sale> refunds)
    {
        var returned = refunds.Where(r => r.RefundOf == Id).SelectMany(r => r.Lines).ToList();
        return Lines
            .Select(l => l with
            {
                Quantity = l.Quantity + returned.Where(r => r.Barcode == l.Barcode && r.UnitPrice == l.UnitPrice).Sum(r => r.Quantity)
            })
            .Where(l => l.Quantity > 0)
            .ToList();
    }
}
