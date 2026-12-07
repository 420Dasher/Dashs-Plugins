using Dalamud.Configuration;

namespace GateAnnouncer;

public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; }
    public bool Enabled { get; set; } = true;
    public bool Automatic { get; set; }
    public bool PreventDuplicates { get; set; } = true;
    public bool GoldSaucerOnly { get; set; } = true;
    public bool Diagnostics { get; set; }
    public bool DryRun { get; set; }
    public uint ScheduleFilter { get; set; } = 31;
    public Dictionary<ulong, HashSet<string>> Destinations { get; set; } = [];
    public List<Submission> RecentSubmissions { get; set; } = [];
    public List<ForecastSubmission> RecentForecasts { get; set; } = [];

    internal bool WasAnnouncementSubmitted(Announcement announcement, string key) =>
        RecentSubmissions.Any(sent => sent.Character == announcement.Character && sent.World == announcement.World
            && sent.Gate == announcement.Gate.Key && sent.StartsAt == announcement.StartsAt.ToUnixTimeSeconds()
            && sent.Destination == key);

    internal bool WasForecastSubmitted(Announcement anchor, string key) =>
        RecentForecasts.Any(sent => sent.Character == anchor.Character && sent.World == anchor.World
            && sent.HourStart == anchor.StartsAt.ToUnixTimeSeconds() && sent.Destination == key);

    public sealed record Submission(ulong Character, uint World, long StartsAt, uint Gate, string Destination);
    public sealed record ForecastSubmission(ulong Character, uint World, long HourStart, string Destination);
}
