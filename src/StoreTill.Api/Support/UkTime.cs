namespace StoreTill.Api.Support;

/// <summary>Times are kept in UTC and shown in UK time, wherever the server is.</summary>
public static class UkTime
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    public static DateTime ToUk(this DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone);

    public static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow.ToUk());
}
