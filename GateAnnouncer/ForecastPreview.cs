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

    internal ForecastSlot[] SlotsFor(Configuration settings, string key, long now)
    {
        var eligible = Slots.Where(slot => slot.StartsAt > now
            && !settings.HasForecastCoverage(Character, World, key, slot.StartsAt, slot.Confirmed)
            && !settings.WasSingleSlotSubmitted(Character, World, key, slot.StartsAt)).ToArray();
        // The hourly message needs a new prediction to share. A lone confirmation belongs to the single-GATE workflow.
        return Mode == ForecastMode.Hourly && eligible.All(slot => slot.Confirmed) ? [] : eligible;
    }

    internal bool CanDispatchSlots(Configuration settings, string key, ForecastSlot[] approved, long now) =>
        approved.Length > 0 && approved.All(slot => slot.StartsAt > now)
        && approved.SequenceEqual(SlotsFor(settings, key, now));

    internal string SlotLabel(ForecastSlot slot)
    {
        var time = DateTimeOffset.FromUnixTimeSeconds(slot.StartsAt);
        if (Mode == ForecastMode.Hourly)
            return time.ToString(":mm", CultureInfo.InvariantCulture);

        var label = time.ToString("HH:mm", CultureInfo.InvariantCulture);
        var date = DateTimeOffset.FromUnixTimeSeconds(Slots[0].StartsAt).Date;
        return time.Date == date ? label : $"{label} ({time.ToString("d MMM", CultureInfo.InvariantCulture)})";
    }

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
        if (Mode == ForecastMode.Upcoming)
            yield return ("Gold Saucer forecast (UTC) — ", null);
        else
            yield return ("Here's what's coming up at the Gold Saucer this hour! ", null);

        var needsForecastLabel = Mode == ForecastMode.Hourly;
        for (var index = 0; index < slots.Length; index++)
        {
            var slot = slots[index];
            var prefix = index == 0 ? "" : ", then ";
            if (slot.Confirmed)
                prefix = "Keeper confirmed ";
            else if (needsForecastLabel)
            {
                prefix = "Forecast ";
                needsForecastLabel = false;
            }
            yield return ($"{prefix}{SlotLabel(slot)} — ", slot.Gate);
            if (slot.Confirmed)
                yield return (". ", null);
        }
        yield return (".", null);
    }
}
