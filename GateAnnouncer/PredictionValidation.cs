using System.Text.Json;
using Dalamud.Plugin.Services;

namespace GateAnnouncer;

internal sealed class PredictionValidation(string path, IPluginLog log)
{
    private const int RetainedObservations = 512;
    private readonly object sync = new();
    private Observation[] records = Load(path, log);
    private bool writing;
    private bool dirty;

    internal readonly record struct Progress(int Observed, int Matched, int Mismatched, int Conflicting, int Covered);

    private sealed record Observation(string Build, string Model, long Start, long ObservedAt, uint Actual,
        uint Predicted, uint Venue, bool Conflicting = false);

    internal void Record(string build, DateTimeOffset start, DateTimeOffset observedAt, uint actual, uint venue)
    {
        var slot = start.ToUnixTimeSeconds();
        if (slot != GatePrediction.SlotAt(slot))
            return;

        lock (sync)
        {
            var index = Array.FindIndex(records, row => row.Build == build && row.Model == GatePrediction.Revision && row.Start == slot);
            if (index >= 0)
            {
                var previous = records[index];
                if (previous.Conflicting || previous.Actual == actual)
                    return;
                records[index] = previous with { Conflicting = true };
            }
            else
            {
                records = [.. records.TakeLast(RetainedObservations - 1),
                    new(build, GatePrediction.Revision, slot, observedAt.ToUnixTimeSeconds(), actual, GatePrediction.Predict(slot), venue)];
            }
            dirty = true;
            if (!writing)
            {
                writing = true;
                _ = Task.Run(Persist);
            }
        }
    }

    internal Progress GetProgress(string build)
    {
        lock (sync)
        {
            var relevant = records.Where(row => row.Build == build && row.Model == GatePrediction.Revision).ToArray();
            var matched = relevant.Where(row => !row.Conflicting && row.Actual == row.Predicted).ToArray();
            var conflicts = relevant.Count(row => row.Conflicting);
            var observed = relevant.Length - conflicts;
            return new(observed, matched.Length, observed - matched.Length, conflicts,
                matched.Select(row => (GatePrediction.PoolIndex(row.Start), row.Actual)).Distinct().Count());
        }
    }

    private void Persist()
    {
        while (true)
        {
            Observation[] snapshot;
            lock (sync)
            {
                if (!dirty)
                {
                    writing = false;
                    return;
                }
                dirty = false;
                snapshot = (Observation[])records.Clone();
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temporary = path + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(snapshot));
                File.Move(temporary, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Warning(ex, "Could not save local GATE prediction observations.");
            }
        }
    }

    private static Observation[] Load(string path, IPluginLog log)
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<Observation[]>(File.ReadAllText(path)) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            log.Warning(ex, "Could not read local GATE prediction observations.");
        }
        return [];
    }
}
