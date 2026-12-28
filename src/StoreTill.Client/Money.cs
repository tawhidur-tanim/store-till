using System.Globalization;

namespace StoreTill.Client;

public static class Money
{
    private static readonly CultureInfo Uk = CultureInfo.GetCultureInfo("en-GB");

    // No thousands commas, or "7,50" would be read as 750.
    private const NumberStyles Style = NumberStyles.AllowCurrencySymbol | NumberStyles.AllowDecimalPoint
        | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite;

    public static string Pounds(this decimal amount) => amount.ToString("C", Uk);

    public static bool TryRead(string text, out decimal amount) =>
        decimal.TryParse(text, Style, Uk, out amount) && amount >= 0 && amount == decimal.Round(amount, 2);
}
