namespace DataLoader.Core.Dispatcher;

/// <summary>
/// US Central, the one time zone the dispatcher works in (spec A.1, A.2). Fixed in code, not a
/// setting. A <see cref="DateTimeOffset"/> carries its offset, so the repeated 01:00-02:00 hour
/// on the fall-back day stays unambiguous.
/// </summary>
public static class CentralTime
{
    public const string ZoneId = "Central Standard Time";

    public static TimeZoneInfo Zone { get; } = FindZone();

    private static TimeZoneInfo FindZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(ZoneId); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.FindSystemTimeZoneById("America/Chicago"); }
    }

    public static DateTimeOffset ToCentral(DateTimeOffset value) => TimeZoneInfo.ConvertTime(value, Zone);

    public static DateTimeOffset Now(TimeProvider time) => ToCentral(time.GetUtcNow());
}
