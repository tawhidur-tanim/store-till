namespace StoreTill.Core;

public record CashCount(decimal Counted, string CountedBy);

/// <summary>What one till took in a day, less refunds. Counted and Difference are empty until someone counts the cash.</summary>
public record TillTotals(int Till, int Sales, decimal Cash, decimal Card, decimal? Counted, string? CountedBy)
{
    public decimal? Difference => Counted - Cash;
}

public enum ClueKind { EnteredTwice, CashShouldBeCard, CardShouldBeCash, DigitsSwapped, OneNote }

/// <summary>Something that would explain the difference exactly. It is a place to look, not proof.</summary>
public record CashClue(ClueKind Kind, decimal Amount, DateTimeOffset? SoldAt = null, string? Items = null);

/// <summary>Mistakes in the count itself, which no sale will show.</summary>
public static class CountMistakes
{
    private static readonly decimal[] Notes = [5, 10, 20, 50];

    public static IEnumerable<CashClue> Find(decimal expected, decimal counted)
    {
        if (DigitsSwapped(expected, counted))
            yield return new CashClue(ClueKind.DigitsSwapped, expected);
        var difference = Math.Abs(counted - expected);
        if (Notes.Contains(difference))
            yield return new CashClue(ClueKind.OneNote, difference);
    }

    // 152.40 typed as 125.40
    private static bool DigitsSwapped(decimal expected, decimal counted)
    {
        var a = expected.ToString("F2");
        var b = counted.ToString("F2");
        if (a.Length != b.Length || a == b)
            return false;
        var i = 0;
        while (a[i] == b[i])
            i++;
        return i + 1 < a.Length && a[i] == b[i + 1] && a[i + 1] == b[i] && a[(i + 2)..] == b[(i + 2)..];
    }
}
