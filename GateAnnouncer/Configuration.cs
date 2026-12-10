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

    internal void RememberForecast(ForecastPreview preview, string key, ForecastSlot[] slots, long now)
    {
        ForecastSlots.RemoveAll(sent => sent.StartsAt + 3600 <= now);
        RecentForecasts.RemoveAll(sent => sent.HourStart + 3600 <= now);
        foreach (var slot in slots)
            ForecastSlots.Add(new(preview.Character, preview.World, slot.StartsAt, key, slot.Confirmed));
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
