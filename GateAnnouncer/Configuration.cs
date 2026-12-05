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

    public sealed record Submission(ulong Character, uint World, long StartsAt, uint Gate, string Destination);
}
