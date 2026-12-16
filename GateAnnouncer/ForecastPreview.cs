using System.Globalization;
using Dalamud.Game.Text.SeStringHandling;

namespace GateAnnouncer;

internal enum ForecastMode { Hourly, Upcoming }

internal readonly record struct ForecastSlot(long StartsAt, uint Gate, bool Confirmed = false);

internal sealed record ForecastPreview(ForecastMode Mode, ulong Character, uint World, string GameBuild,
    ForecastSlot[] Slots, Announcement? LiveAnchor = null, uint Context = 0)
{
    internal static ForecastPreview Upcoming(long now, ulong character, uint world, string build)
    {
        var first = GatePrediction.SlotAt(now) + GatePrediction.SlotSeconds;
        return new(ForecastMode.Upcoming, character, world, build, PredictSlots(first));
    }

    internal static ForecastPreview Hourly(long now, ulong character, uint world, string build,
        Configuration settings, Announcement? anchor)
    {
        var current = GatePrediction.SlotAt(now);
        var hour = current - GatePrediction.PoolIndex(current) * GatePrediction.SlotSeconds;
        var live = anchor != null && anchor.Character == character && anchor.World == world
            && HourlyForecast.IsReviewWindowOpen(anchor, DateTimeOffset.FromUnixTimeSeconds(now)) ? anchor : null;
        var saved = settings.HourlyPreviews.Where(entry => entry.Character == character && entry.World == world
            && entry.Build == build && (entry.HourStart == hour || entry.HourStart == hour + 3600))
            .MaxBy(entry => entry.HourStart);
        var first = live?.StartsAt.ToUnixTimeSeconds() ?? saved?.HourStart ?? hour;
        var slots = PredictSlots(first);
        if ((live?.Gate.Key ?? saved?.Gate) is { } confirmed)
            slots[0] = new(first, confirmed, Confirmed: true);
        return new(ForecastMode.Hourly, character, world, build, slots, live);
    }

    private static ForecastSlot[] PredictSlots(long start) => [Predict(start), Predict(start + GatePrediction.SlotSeconds),
        Predict(start + 2 * GatePrediction.SlotSeconds)];

    private static ForecastSlot Predict(long start) => new(start, GatePrediction.Predict(start));

    internal bool IsFresh(long now) => Slots[0].StartsAt > now;

    internal bool HourlyAlreadySubmitted(Configuration settings, string destination) =>
        Mode == ForecastMode.Hourly && settings.HasCompletedHourly(Character, World, destination, Slots[0].StartsAt);

    internal string? SlotSuppression(Configuration settings, string key, ForecastSlot slot, long now) =>
        Mode == ForecastMode.Hourly
            ? !IsFresh(now) ? "hour already started" : HourlyAlreadySubmitted(settings, key) ? "complete Hourly already submitted" : null
            : slot.StartsAt <= now ? "slot already started"
                : settings.WasSingleSlotSubmitted(Character, World, key, slot.StartsAt) ? "single announcement already submitted"
                : settings.HasForecastCoverage(Character, World, key, slot.StartsAt, slot.Confirmed) ? "already shared as a forecast" : null;

    internal ForecastSlot[] SlotsFor(Configuration settings, string key, long now) =>
        Mode == ForecastMode.Hourly
            ? SlotSuppression(settings, key, Slots[0], now) == null ? Slots : []
            : Slots.Where(slot => SlotSuppression(settings, key, slot, now) == null).ToArray();

    internal bool CanDispatchSlots(Configuration settings, string key, ForecastSlot[] approved, long now) =>
        approved.Length > 0 && approved.All(slot => slot.StartsAt > now)
        && approved.SequenceEqual(SlotsFor(settings, key, now));

    internal ForecastSlot[] AutomaticSlots(Configuration settings, string destination, long now)
    {
        var slots = SlotsFor(settings, destination, now);
        return LiveAnchor is { } anchor
            && HourlyForecast.IsUpcomingConfirmation(anchor, DateTimeOffset.FromUnixTimeSeconds(now))
            && slots is [{ Confirmed: true }, _, _] ? slots : [];
    }

    internal bool IsKeeperConfirmed(ForecastSlot slot, Configuration settings, Announcement? pending)
    {
        if (Mode == ForecastMode.Hourly)
            return slot.Confirmed;
        if (pending != null && pending.Character == Character && pending.World == World
            && pending.StartsAt.ToUnixTimeSeconds() == slot.StartsAt)
            return pending.Gate.Key == slot.Gate;

        return settings.RecentSubmissions.Any(sent => sent.Character == Character && sent.World == World
            && sent.StartsAt == slot.StartsAt && sent.Gate == slot.Gate);
    }

    private static string SlotLabel(ForecastSlot slot) =>
        DateTimeOffset.FromUnixTimeSeconds(slot.StartsAt).ToString(":mm", CultureInfo.InvariantCulture);

    internal SeString Build(ForecastSlot[] slots, Func<uint, DictionaryEntry> title)
    {
        var builder = new SeStringBuilder();
        foreach (var (text, gate) in MessageParts(slots))
        {
            builder.AddText(text);
            if (gate is { } key)
                builder.Add(title(key).Payload());
        }
        return builder.Build();
    }

    internal string Text(ForecastSlot[] slots, Func<uint, string> gateName) =>
        string.Concat(MessageParts(slots).Select(part => part.Text + (part.Gate is { } key ? gateName(key) : "")));

    private IEnumerable<(string Text, uint? Gate)> MessageParts(ForecastSlot[] slots)
    {
        var firstPrediction = 0;
        if (Mode == ForecastMode.Hourly && slots.Length > 0 && slots[0].Confirmed)
        {
            yield return ($"Next GATE at {SlotLabel(slots[0])} — ", slots[0].Gate);
            firstPrediction = 1;
        }
        if (firstPrediction < slots.Length)
        {
            var heading = Mode == ForecastMode.Upcoming ? "Next GATEs (forecast) — "
                : firstPrediction == 0 ? "Gold Saucer forecast: " : ". Forecast for the rest of the hour: ";
            yield return (heading, null);
        }
        for (var index = firstPrediction; index < slots.Length; index++)
        {
            var slot = slots[index];
            yield return (index == firstPrediction ? "" : ", then ", slot.Gate);
            yield return ($" at {SlotLabel(slot)}", null);
        }
        yield return (".", null);
    }
}
