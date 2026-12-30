using StoreTill.Core;

namespace StoreTill.Api.Support;

// What the end of day page can say about a shop's day.
public class StoreDay(DateOnly day, List<TillRow> status, List<TillTotals> totals)
{
    private const string NotAllIn = "Not all sales are in";

    public List<int> Tills { get; } = status.Select(t => t.Till).Union(totals.Select(t => t.Till)).Order().ToList();

    public TillTotals? Totals(int till) => totals.SingleOrDefault(t => t.Till == till);

    // Whether the till may still have sales for this day to send.
    public bool Behind(int till)
    {
        if (Status(till) is not { } now)
            return false;
        if (now.Waiting == 0 && Totals(till) is { Counted: not null, SoldSinceCount: false })
            return false;
        // A blocked till can send nothing more.
        if (now.Problem == "Blocked")
            return day <= DateOnly.FromDateTime(now.LastSeen!.Value.ToUk()).AddDays(1);
        return now.Waiting > 0 || now.Problem == "Not heard from";
    }

    public bool Behind() => Tills.Any(Behind);

    public string Problems(int till) =>
        Status(till) is not { } now ? ""
        : string.Join(", ", new[] { now.Problem, now.Waiting > 0 ? $"{now.Waiting} waiting" : null }.Where(x => x is not null));

    public string Difference(TillTotals till) =>
        Behind(till.Till) ? NotAllIn
        : till.SoldSinceCount ? TillTotals.CountAgain
        : till.Difference is { } difference ? Compare(difference)
        : "Not counted yet";

    // The whole shop's difference only means something once every till is counted.
    public (decimal? Counted, string Difference) Total()
    {
        if (Behind())
            return (null, NotAllIn);
        if (totals.Count == 0)
            return (null, "");
        if (totals.Any(t => t.Difference is null || t.SoldSinceCount))
            return (null, "Not all counted");
        return (totals.Sum(t => t.Counted!.Value), Compare(totals.Sum(t => t.Difference!.Value)));
    }

    // What the till last reported, if that is recent enough to matter for this day.
    private TillRow? Status(int till) =>
        status.SingleOrDefault(t => t.Till == till) is { LastSeen: { } seen } now && day >= DateOnly.FromDateTime(seen.ToUk()).AddDays(-1)
            ? now
            : null;

    private static string Compare(decimal difference) => difference == 0 ? "Matches" : TillTotals.OverOrShort(difference);
}
