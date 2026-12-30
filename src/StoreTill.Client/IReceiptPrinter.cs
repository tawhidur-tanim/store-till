using StoreTill.Core;

namespace StoreTill.Client;

public interface IReceiptPrinter
{
    bool Print(Sale sale, string? servedBy, TimeZoneInfo zone);
}
