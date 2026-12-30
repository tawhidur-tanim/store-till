using System.Globalization;
using System.Text;
using StoreTill.Core;

namespace StoreTill.Client;

public class ReceiptPrinter(string folder) : IReceiptPrinter
{
    private const int Width = 42;
    private static readonly byte[] Start = [0x1B, (byte)'@'];
    private static readonly byte[] FeedAndCut = [0x1D, (byte)'V', 66, 0];

    private static readonly Encoding Letters = CodePagesEncodingProvider.Instance.GetEncoding(437)!;

    public bool Print(Sale sale, string? servedBy, TimeZoneInfo zone)
    {
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder,
                $"{sale.TradingDay.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}-{sale.Store}-{sale.Till}-{sale.Receipt}.prn"),
                [.. Start, .. Clean(Letters.GetBytes(Text(sale, servedBy, zone))), .. FeedAndCut]);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // A name must not send the printer a command. Checked after encoding.
    private static IEnumerable<byte> Clean(byte[] text) => text.Select(b => b < 32 && b != '\n' ? (byte)'?' : b);

    private static string Text(Sale sale, string? servedBy, TimeZoneInfo zone)
    {
        var text = new StringBuilder();
        var soldAt = TimeZoneInfo.ConvertTime(sale.SoldAt, zone).ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);
        text.Append($"Store {sale.Store}\n{soldAt}\n");
        text.Append($"Receipt {sale.Store}-{sale.Till}-{sale.Receipt}\n");
        if (servedBy is not null)
            text.Append($"Served by {servedBy.ReplaceLineEndings(" ")}\n");
        text.Append('\n');
        if (sale.RefundOf is not null)
            text.Append("REFUND\n");
        foreach (var line in sale.Lines)
            text.Append(Row($"{Math.Abs(line.Quantity)} x {line.Name.ReplaceLineEndings(" ")}", line.LineTotal));
        text.Append('\n').Append(Row($"Total, by {sale.Payment.ToString().ToLowerInvariant()}", sale.Total));
        return text.ToString();
    }

    private static string Row(string name, decimal amount)
    {
        var price = amount.Pounds();
        var space = Width - price.Length - 1;
        return $"{(name.Length > space ? name[..space] : name).PadRight(space)} {price}\n";
    }
}
