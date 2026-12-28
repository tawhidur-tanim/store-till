using StoreTill.Core;

namespace StoreTill.Api;

public static class SaleRules
{
    public static bool IsMoney(decimal amount) => amount == decimal.Round(amount, 2) && Math.Abs(amount) < 10_000_000;

    public static bool IsSensible(DateOnly day) => day.Year is >= 2020 and < 2100;

    /// <summary>Returns what is wrong with the sale, or null if it can be stored.</summary>
    public static string? Check(Sale sale)
    {
        if (sale.Id == Guid.Empty)
            return "The sale has no id.";
        if (string.IsNullOrWhiteSpace(sale.Store) || sale.Store.Length > 10)
            return "The store code is missing or too long.";
        if (sale.Till <= 0)
            return "The till number is missing.";
        if (!IsSensible(sale.TradingDay) || !IsSensible(DateOnly.FromDateTime(sale.SoldAt.UtcDateTime)))
            return "The date is wrong.";
        if (!Enum.IsDefined(sale.Payment))
            return "The payment method is not known.";
        if (sale.Lines is not { Count: > 0 and <= 200 })
            return "The sale has no items, or more than 200.";
        if (sale.Lines.Any(l => l is null || l.UnitPrice < 0 || !IsMoney(l.UnitPrice) || Math.Abs((long)l.Quantity) > 10_000))
            return "An item has a wrong quantity or price.";
        if (sale.Lines.Any(l => sale.RefundOf is null ? l.Quantity <= 0 : l.Quantity >= 0))
            return "Sales need quantities above zero, and refunds need them below zero.";
        if (sale.Lines.Any(l => string.IsNullOrWhiteSpace(l.Barcode) || l.Barcode.Length > 20 || l.Name is null or { Length: > 100 }))
            return "An item has a wrong barcode or name.";
        if (!IsMoney(sale.Total) || sale.Total != sale.Lines.Sum(l => l.LineTotal))
            return "The total does not match the items.";
        return null;
    }
}
