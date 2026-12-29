namespace StoreTill.Api.Data;

/// <summary>A shop's day whose totals didn't match its sales, and how many rows were changed.</summary>
public record TotalFix(string Store, DateTime Day, int Rows)
{
    public override string ToString() => $"store {Store}, {Day:yyyy-MM-dd}: put right {Rows} daily totals";
}

public interface IDailyTotals
{
    /// <summary>Puts right any total that doesn't match the sales. Each shop's day is reported once it is saved.</summary>
    Task CheckAsync(Action<TotalFix> fixedOne, CancellationToken stop = default);
}
