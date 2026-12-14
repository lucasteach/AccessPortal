using System.Globalization;
using Guichet.Acces.Application.Configuration;
using Guichet.Acces.Web.Configuration;

namespace Guichet.Acces.Web.Formatting;

public sealed class DisplayClock : IDisplayTimeZoneProvider
{
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-CA");
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-CA");
    private readonly PortalSettingsStore? _settingsStore;
    private readonly string? _fixedTimeZoneId;

    public DisplayClock(PortalSettingsStore settingsStore)
    {
        _settingsStore = settingsStore;
    }

    public DisplayClock(string? timeZoneId)
    {
        _fixedTimeZoneId = timeZoneId;
    }

    public TimeZoneInfo TimeZone =>
        ResolveTimeZone(_settingsStore?.Current.TimeZone ?? _fixedTimeZoneId);

    public DateTimeOffset ToDisplayTime(DateTimeOffset value) =>
        TimeZoneInfo.ConvertTime(value, TimeZone);

    public DateTimeOffset FromDisplayLocal(DateTime localDateTime)
    {
        var unspecified = DateTime.SpecifyKind(localDateTime, DateTimeKind.Unspecified);
        var timeZone = TimeZone;
        if (timeZone.IsInvalidTime(unspecified))
        {
            unspecified = unspecified.AddHours(1);
        }

        return new DateTimeOffset(unspecified, timeZone.GetUtcOffset(unspecified));
    }

    public string FormatDate(DateTimeOffset value, bool english = false) =>
        ToDisplayTime(value).ToString(english ? "MMM d, yyyy" : "d MMM yyyy", english ? English : French);

    public string FormatDateTime(DateTimeOffset value, bool english = false) =>
        ToDisplayTime(value).ToString(english ? "MMM d, yyyy, HH:mm" : "d MMM yyyy, HH 'h' mm", english ? English : French);

    public string FormatDateTimeWithUtc(DateTimeOffset value, bool english = false)
    {
        var local = ToDisplayTime(value);
        var utc = value.ToUniversalTime();
        return english
            ? $"{local.ToString("MMM d, yyyy, HH:mm", English)} ({utc.ToString("HH:mm", English)} UTC)"
            : $"{local.ToString("d MMM yyyy, HH 'h' mm", French)} ({utc.ToString("HH 'h' mm", French)} UTC)";
    }

    public string FormatTime(DateTimeOffset value) =>
        ToDisplayTime(value).ToString("HH:mm", French);

    public string FormatDateTimeCompact(DateTimeOffset value, bool english = false) =>
        ToDisplayTime(value).ToString(english ? "MMM d, yyyy, HH:mm" : "d MMM yyyy, HH:mm", english ? English : French);

    private static TimeZoneInfo ResolveTimeZone(string? configured)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured))
        {
            candidates.Add(configured.Trim());
        }

        candidates.Add("America/Toronto");
        candidates.Add("Eastern Standard Time");

        foreach (var id in candidates)
        {
            if (TimeZoneInfo.TryFindSystemTimeZoneById(id, out var tz))
            {
                return tz;
            }
        }

        return TimeZoneInfo.Local;
    }
}
