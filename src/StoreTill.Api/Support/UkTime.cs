namespace StoreTill.Api.Support;

public static class UkTime
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    public static DateTime ToUk(this DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone);

    // A time that happens twice is taken as the later one.
    public static DateTime ToUtc(this DateTime uk) => TimeZoneInfo.ConvertTimeToUtc(uk, Zone);

    public static bool IsTwice(DateTime uk) => Zone.IsAmbiguousTime(uk);

    public static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow.ToUk());
}
