using System.Globalization;
using System.Text;
using StoreTill.Core;

namespace StoreTill.Client;

/// <summary>Writes receipts as ESC/POS, the commands most receipt printers understand. Each one goes to its own file in the folder.</summary>
public class ReceiptPrinter(string folder)
{
    private const int Width = 42;
    private static readonly byte[] Start = [0x1B, (byte)'@'];
    private static readonly byte[] FeedAndCut = [0x1D, (byte)'V', 66, 0];

    // The character set printers start with. It has a pound sign.
    private static readonly Encoding Letters = CodePagesEncodingProvider.Instance.GetEncoding(437)!;

    /// <summary>Returns false if it didn't print. The sale is already saved, so it can be printed again.</summary>
    public bool Print(Sale sale, string? servedBy, TimeZoneInfo zone)
    {
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, $"{sale.TradingDay:yyyyMMdd}-{sale.Store}-{sale.Till}-{sale.Receipt}.prn"), [.. Start, .. Clean(Letters.GetBytes(Text(sale, servedBy, zone))), .. FeedAndCut]);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // A name must not be able to send the printer a command, such as opening the cash drawer.
    // Checked after encoding, because an arrow in the text turns into the byte that starts a command.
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
