namespace StoreTill.Api.Support;

/// <summary>Times are kept in UTC and shown in UK time, wherever the server is.</summary>
public static class UkTime
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    public static DateTime ToUk(this DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone);

    /// <summary>The other way. When the clocks go back, an hour happens twice and the later one is taken.</summary>
    public static DateTime ToUtc(this DateTime uk) => TimeZoneInfo.ConvertTimeToUtc(uk, Zone);

    public static bool IsTwice(DateTime uk) => Zone.IsAmbiguousTime(uk);

    public static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow.ToUk());
}
