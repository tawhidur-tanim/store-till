using System.Globalization;

namespace StoreTill.Api.Support;

public static class StockForm
{
    public const int MostItems = 500;
    public const int MostOfOne = 100_000;

    public static List<(string Barcode, string Number, string Where)> Typed(IReadOnlyDictionary<string, string> boxes, string lines)
    {
        var typed = boxes.Select(b => (b.Key, b.Value.Trim(), $"Barcode {b.Key}")).ToList();
        foreach (var (i, line) in lines.ReplaceLineEndings("\n").Split('\n').Index())
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            var parts = line.Split(',', 2, StringSplitOptions.TrimEntries);
            typed.Add((parts[0], parts.Length > 1 ? parts[1] : "", $"Line {i + 1}"));
        }
        return typed;
    }

    public static (Dictionary<string, int> Items, List<string> Problems) Read(
        List<(string Barcode, string Number, string Where)> typed, IReadOnlyDictionary<string, string> names, int least)
    {
        var items = new Dictionary<string, int>();
        var problems = new List<string>();
        if (typed.Count == 0)
            problems.Add("Type a number for at least one item.");
        if (typed.Count > MostItems)
            return (items, [$"At most {MostItems} items at a time."]);
        foreach (var (barcode, text, where) in typed)
        {
            if (!names.TryGetValue(barcode, out var name))
                problems.Add($"{where}: there is no item with that barcode.");
            else if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < least || number > MostOfOne)
                problems.Add($"{where}: give a whole number from {least} to {MostOfOne:N0}.");
            else if (!items.TryAdd(barcode, number))
                problems.Add($"{where}: {name} is entered twice.");
        }
        return (items, problems);
    }

    public static (DateTime Utc, string? Problem) Time(string typed, DateTime? now = null)
    {
        if (!DateTime.TryParseExact(typed, ["yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var uk)
            || uk.Year is < 2020 or > 2099)
            return (default, "Give the date and time, from 2020 on.");
        DateTime utc;
        try
        {
            utc = uk.ToUtc();
        }
        catch (ArgumentException)
        {
            return (default, "That time was skipped when the clocks went forward.");
        }
        var present = now ?? DateTime.UtcNow;
        // 01:30 happens twice when the clocks go back.
        if (utc > present && UkTime.IsTwice(uk))
            utc = utc.AddHours(-1);
        return utc > present ? (default, "That time hasn't happened yet.") : (utc, null);
    }

    public static string Now => DateTime.UtcNow.ToUk().ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
}
