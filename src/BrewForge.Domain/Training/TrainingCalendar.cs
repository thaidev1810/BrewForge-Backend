using BrewForge.Domain.Launch;

namespace BrewForge.Domain.Training;

/// <summary>Training dates use the chain's Vietnam calendar. Instants remain UTC.
/// Existing cycles retain their recorded UTC calendar until a new cycle starts.</summary>
public static class TrainingCalendar
{
    public const string TimeZone = "Asia/Ho_Chi_Minh";
    public const string LegacyTimeZone = "UTC";

    public static DateOnly DateOf(DateTimeOffset instant, string timeZone = TimeZone) =>
        timeZone == LegacyTimeZone ? DateOnly.FromDateTime(instant.UtcDateTime) : TradingCalendar.DateOf(instant);

    public static DateTimeOffset EndExclusive(DateOnly dueDate, string timeZone) =>
        new DateTimeOffset(dueDate.AddDays(1).ToDateTime(TimeOnly.MinValue),
            timeZone == LegacyTimeZone ? TimeSpan.Zero : TradingCalendar.Offset).ToUniversalTime();
}
