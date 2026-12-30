using System.Globalization;

namespace StoreTill.Core;

public record Product(string Barcode, string Name, decimal Price);

public enum PaymentMethod { Cash, Card }

public record SaleLine(string Barcode, string Name, int Quantity, decimal UnitPrice)
{
    public decimal LineTotal => Quantity * UnitPrice;

    // A screen reader reads a row in a list by this.
    public override string ToString() => string.Create(CultureInfo.GetCultureInfo("en-GB"), $"{Quantity} x {Name}, {UnitPrice:C} each");
}

public record Sale(
    Guid Id, string Store, int Till, DateOnly TradingDay, DateTimeOffset SoldAt,
    PaymentMethod Payment, decimal Total, IReadOnlyList<SaleLine> Lines, Guid? RefundOf = null,
    int? SoldBy = null, int? ApprovedBy = null, int? Receipt = null, bool? Restock = null)
{
    // Head office refuses more than this.
    public const int MostLines = 200;
    public static bool IsSensible(DateOnly day) => day.Year is >= 2020 and < 2100;

    public Sale Refund(SaleLine line, int till, PaymentMethod payment, DateTimeOffset localTime) =>
        new(Guid.CreateVersion7(), Store, till, DateOnly.FromDateTime(localTime.DateTime), localTime.ToUniversalTime(),
            payment, -line.UnitPrice, [line with { Quantity = -1 }], Id);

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
