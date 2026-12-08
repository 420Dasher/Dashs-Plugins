using System.Globalization;
using Microsoft.Win32;

namespace GateAnnouncer;

internal static class ScheduleDisplay
{
    internal readonly record struct Row(DateTimeOffset LocalStart, uint Gate, bool IsNext);

    internal static IEnumerable<Row> Upcoming(long now, uint filter, TimeZoneInfo zone)
    {
        var current = GatePrediction.SlotAt(now);
        var next = current + GatePrediction.SlotSeconds;
        var shown = 0;
        for (var slot = next; slot <= current + 86400 && shown < 6; slot += GatePrediction.SlotSeconds)
        {
            var gate = GatePrediction.Predict(slot);
            var index = Array.FindIndex(Gate.All, entry => entry.Key == gate);
            if ((filter & (1u << index)) == 0)
                continue;

            var local = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(slot), zone);
            yield return new(local, gate, slot == next);
            shown++;
        }
    }

    internal static (DateOnly Date, TimeSpan Offset) Group(DateTimeOffset start) =>
        (DateOnly.FromDateTime(start.Date), start.Offset);

    internal static string Countdown(DateTimeOffset start, DateTimeOffset now)
    {
        var seconds = (int)Math.Max(0, Math.Ceiling((start - now).TotalSeconds));
        var time = TimeSpan.FromSeconds(seconds);
        return seconds >= 3600
            ? FormattableString.Invariant($"{seconds / 3600:00}:{time.Minutes:00}:{time.Seconds:00}")
            : time.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
    }

    internal static TimeZoneInfo ReadLocalZone()
    {
        // Read the current Windows zone rather than clearing TimeZoneInfo's process-wide cache.
        const string key = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\TimeZoneInformation";
        try
        {
            if (Registry.GetValue(key, "TimeZoneKeyName", null) is not string id || string.IsNullOrWhiteSpace(id))
                return TimeZoneInfo.Local;

            var zone = TimeZoneInfo.FindSystemTimeZoneById(id);
            return Registry.GetValue(key, "DynamicDaylightTimeDisabled", 0) is 1 && zone.SupportsDaylightSavingTime
                ? TimeZoneInfo.CreateCustomTimeZone(id, zone.BaseUtcOffset, zone.DisplayName, zone.StandardName)
                : zone;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return TimeZoneInfo.Local;
        }
    }
}
