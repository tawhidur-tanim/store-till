namespace StoreTill.Core;

public class Basket
{
    private readonly List<SaleLine> _lines = [];

    public IReadOnlyList<SaleLine> Lines => _lines;
    public decimal Total => _lines.Sum(l => l.LineTotal);

    /// <summary>False if the sale already has as many lines as head office takes.</summary>
    public bool Add(Product product)
    {
        // The price is part of the match, so a price change in the middle of a sale starts a new line.
        var index = _lines.FindIndex(l => l.Barcode == product.Barcode && l.UnitPrice == product.Price);
        if (index >= 0)
            _lines[index] = _lines[index] with { Quantity = _lines[index].Quantity + 1 };
        else if (_lines.Count < Sale.MostLines)
            _lines.Add(new SaleLine(product.Barcode, product.Name, 1, product.Price));
        else
            return false;
        return true;
    }

    public void RemoveOne(SaleLine line)
    {
        var index = _lines.IndexOf(line);
        if (index < 0)
            return;
        if (line.Quantity == 1)
            _lines.RemoveAt(index);
        else
            _lines[index] = line with { Quantity = line.Quantity - 1 };
    }

    public void Clear() => _lines.Clear();

    public Sale ToSale(string store, int till, PaymentMethod payment, DateTimeOffset localTime)
    {
        if (_lines.Count == 0)
            throw new InvalidOperationException("The basket is empty.");
        return new Sale(Guid.CreateVersion7(), store, till, DateOnly.FromDateTime(localTime.DateTime),
            localTime.ToUniversalTime(), payment, Total, [.. _lines]);
    }
}
