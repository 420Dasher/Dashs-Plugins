using Dalamud.Configuration;

namespace GateAnnouncer;

public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; }
    public bool Enabled { get; set; } = true;
    public bool Automatic { get; set; }
    // Keep the saved key from the Shout-only testing build.
    public bool AutomaticHourlyShout { get; set; }
    public bool PreventDuplicates { get; set; } = true;
    public bool GoldSaucerOnly { get; set; } = true;
    public bool Diagnostics { get; set; }
    public bool DryRun { get; set; }
    public uint ScheduleFilter { get; set; } = 31;
    public Dictionary<ulong, HashSet<string>> Destinations { get; set; } = [];
    public List<Submission> RecentSubmissions { get; set; } = [];
    public List<ForecastSubmission> RecentForecasts { get; set; } = [];
    public List<ForecastSlotSubmission> ForecastSlots { get; set; } = [];
    public List<ForecastSubmission> CompletedHourlyForecasts { get; set; } = [];
    public List<HourlyPreview> HourlyPreviews { get; set; } = [];

    internal bool WasAnnouncementSubmitted(Announcement announcement, string key) =>
        RecentSubmissions.Any(sent => sent.Character == announcement.Character && sent.World == announcement.World
            && sent.Gate == announcement.Gate.Key && sent.StartsAt == announcement.StartsAt.ToUnixTimeSeconds()
            && sent.Destination == key);

    internal bool HasForecastCoverage(ulong character, uint world, string key, long start, bool confirmed) =>
        ForecastSlots.Any(sent => sent.Character == character && sent.World == world && sent.Destination == key
            && sent.StartsAt == start && (!confirmed || sent.Confirmed))
        || (!confirmed && RecentForecasts.Any(sent => sent.Character == character && sent.World == world
            && sent.Destination == key && (start == sent.HourStart + GatePrediction.SlotSeconds
                || start == sent.HourStart + 2 * GatePrediction.SlotSeconds)));

    internal bool WasSingleSlotSubmitted(ulong character, uint world, string key, long start) =>
        RecentSubmissions.Any(sent => sent.Character == character && sent.World == world
            && sent.Destination == key && sent.StartsAt == start);

    internal bool HasCompletedHourly(ulong character, uint world, string key, long hourStart) =>
        CompletedHourlyForecasts.Contains(new(character, world, hourStart, key));

    internal void MigrateHourlyHistory(long now)
    {
        if (Version >= 1)
            return;

        // Older versions appended each delivery's slots together. Recover only a future
        // confirmed :00 followed by the first coverage of both predictions in that scope.
        // Legacy hour-level records cannot prove that the :00 slot was included.
        var seen = new HashSet<ForecastSubmission>();
        for (var index = 0; index < ForecastSlots.Count; index++)
        {
            var slot = ForecastSlots[index];
            var sent = new ForecastSubmission(slot.Character, slot.World, slot.StartsAt, slot.Destination);
            seen.Add(sent);
            if (!slot.Confirmed || sent.HourStart <= now || sent.HourStart % 3600 != 0
                || index + 2 >= ForecastSlots.Count || RecentForecasts.Contains(sent))
                continue;

            var twenty = ForecastSlots[index + 1];
            var forty = ForecastSlots[index + 2];
            if (IsNewPrediction(twenty, GatePrediction.SlotSeconds)
                && IsNewPrediction(forty, 2 * GatePrediction.SlotSeconds)
                && !CompletedHourlyForecasts.Contains(sent))
                CompletedHourlyForecasts.Add(sent);

            bool IsNewPrediction(ForecastSlotSubmission predicted, int offset) =>
                !predicted.Confirmed && predicted.Character == sent.Character && predicted.World == sent.World
                && predicted.Destination == sent.Destination && predicted.StartsAt == sent.HourStart + offset
                && !seen.Contains(sent with { HourStart = predicted.StartsAt })
                && !WasSingleSlotSubmitted(sent.Character, sent.World, sent.Destination, predicted.StartsAt);
        }
        Version = 1;
    }

    internal void RememberForecast(ForecastPreview preview, string key, ForecastSlot[] slots, long now)
    {
        ForecastSlots.RemoveAll(sent => sent.StartsAt + 3600 <= now);
        RecentForecasts.RemoveAll(sent => sent.HourStart + 3600 <= now);
        CompletedHourlyForecasts.RemoveAll(sent => sent.HourStart + 3600 <= now);
        if (preview.Mode == ForecastMode.Hourly && slots is [{ Confirmed: true }, _, _]
            && slots.SequenceEqual(preview.Slots) && !HasCompletedHourly(preview.Character, preview.World, key, slots[0].StartsAt))
            CompletedHourlyForecasts.Add(new(preview.Character, preview.World, slots[0].StartsAt, key));
        foreach (var slot in slots)
        {
            var sent = new ForecastSlotSubmission(preview.Character, preview.World, slot.StartsAt, key, slot.Confirmed);
            if (!ForecastSlots.Contains(sent))
                ForecastSlots.Add(sent);
        }
    }

    internal bool RememberHourlyPreview(HourlyPreview preview, long now)
    {
        if (HourlyPreviews.Contains(preview))
            return false;
        HourlyPreviews.RemoveAll(saved => saved.HourStart + 3600 <= now || (saved.Character == preview.Character
            && saved.World == preview.World && saved.HourStart == preview.HourStart));
        HourlyPreviews.Add(preview);
        return true;
    }

    public sealed record Submission(ulong Character, uint World, long StartsAt, uint Gate, string Destination);
    public sealed record ForecastSubmission(ulong Character, uint World, long HourStart, string Destination);
    public sealed record ForecastSlotSubmission(ulong Character, uint World, long StartsAt, string Destination, bool Confirmed);
    public sealed record HourlyPreview(ulong Character, uint World, string Build, long HourStart, uint Gate);
}
