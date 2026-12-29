using StoreTill.Core;

namespace StoreTill.Client;

public interface IReceiptPrinter
{
    /// <summary>Returns false if it didn't print. The sale is already saved, so it can be printed again.</summary>
    bool Print(Sale sale, string? servedBy, TimeZoneInfo zone);
}
