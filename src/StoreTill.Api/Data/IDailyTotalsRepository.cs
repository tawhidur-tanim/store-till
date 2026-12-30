namespace StoreTill.Api.Data;

public record TotalFix(string Store, DateTime Day, int Rows)
{
    public override string ToString() => $"store {Store}, {Day:yyyy-MM-dd}: put right {Rows} daily totals";
}

public interface IDailyTotalsRepository
{
    Task CheckAsync(Action<TotalFix> fixedOne, CancellationToken stop = default);
}
