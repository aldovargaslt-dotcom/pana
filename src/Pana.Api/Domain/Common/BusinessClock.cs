namespace Pana.Api.Domain.Common;

/// <summary>
/// The bakery's calendar. Timestamps are stored in UTC, but "today" and every date range
/// belong to the bakery's time zone: at 6 p.m. in Mexico it is already tomorrow in UTC.
/// </summary>
public static class BusinessClock
{
    /// <summary>Overridable at startup with the Business:TimeZone setting.</summary>
    public static TimeZoneInfo Zone { get; set; } = TimeZoneInfo.FindSystemTimeZoneById("America/Mexico_City");

    public static DateTime Now => ToLocal(DateTime.UtcNow);

    /// <summary>Today's calendar date, as stored in date-only columns.</summary>
    public static DateTime Today => DateLabel(Now);

    /// <summary>A calendar date with no time, marked as UTC because PostgreSQL only accepts UTC.</summary>
    public static DateTime DateLabel(DateTime date) => DateTime.SpecifyKind(date.Date, DateTimeKind.Utc);

    public static DateTime ToLocal(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone);

    /// <summary>The UTC instant at which a calendar date starts in the bakery.</summary>
    public static DateTime StartOfDayUtc(DateTime date) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(date.Date, DateTimeKind.Unspecified), Zone);

    /// <summary>Normalizes an incoming date and time. Without an offset it is the bakery's local time.</summary>
    public static DateTime ToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => TimeZoneInfo.ConvertTimeToUtc(value, Zone)
    };
}
