using System.Text.Json;
using Dalamud.Plugin.Services;

namespace GateAnnouncer;

internal sealed class PredictionValidation : IDisposable
{
    private const int RetainedObservations = 512;
    private const int LedgerVersion = 1;
    private readonly string path;
    private readonly IPluginLog? log;
    private readonly object sync = new();
    private readonly CancellationTokenSource shutdown = new();
    private readonly FileStream? session;
    private readonly bool canWrite;
    private readonly bool recoveredCleanly;
    private Observation[] records = [];
    private readonly HashSet<Profile> blocked = [];
    private Task? writer;
    private bool dirty;
    private bool writeFailed;
    private bool closing;
    private bool sessionPending;

    internal readonly record struct Progress(int Observed, int Matched, int Mismatched, int Conflicting, int Covered,
        bool DriftDetected = false, bool HistoryUnavailable = false);

    private sealed record Profile(string Build, string Model);

    private sealed record Observation(string Build, string Model, long Start, long ObservedAt, uint Actual,
        uint Predicted, uint Venue, bool Conflicting = false);

    private sealed record Ledger(int Version, Observation[] Records, Profile[] Blocked);

    internal PredictionValidation(string path, IPluginLog? log)
    {
        var legacyPath = Path.GetFullPath(path);
        this.path = Path.ChangeExtension(legacyPath, ".v1.json");
        this.log = log;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(this.path)!);
            session = new FileStream(this.path + ".session", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            // A pending marker means the previous session may have lost evidence before saving it.
            var hasSessionMarker = session.Length != 0;
            sessionPending = hasSessionMarker && (session.Length != 1 || session.ReadByte() != 0);
            dirty = Load(legacyPath, hasSessionMarker && !sessionPending);
            canWrite = true;
            recoveredCleanly = !sessionPending;
            if (sessionPending)
                log?.Warning("The previous GateAnnouncer session left an unfinished prediction history write. Forecast sharing is paused.");
            if (dirty)
            {
                lock (sync)
                    writer = Task.Run(PersistAsync);
            }
        }
        catch (Exception ex) when (IsStorageFailure(ex) || ex is JsonException)
        {
            log?.Warning(ex, "Could not open local GATE prediction history. Forecast sharing is paused.");
        }
    }

    internal void Record(string build, DateTimeOffset start, DateTimeOffset observedAt, uint actual, uint venue)
    {
        var slot = start.ToUnixTimeSeconds();
        if (slot != GatePrediction.SlotAt(slot))
            return;

        lock (sync)
        {
            if (closing)
                return;

            var profile = new Profile(build, GatePrediction.Revision);
            var index = Array.FindIndex(records, row => row.Build == profile.Build && row.Model == profile.Model && row.Start == slot);
            bool drift;
            if (index >= 0)
            {
                var previous = records[index];
                if (previous.Conflicting || previous.Actual == actual)
                    return;
                records[index] = previous with { Conflicting = true };
                drift = blocked.Add(profile);
            }
            else
            {
                var predicted = GatePrediction.Predict(slot);
                records = [.. records.TakeLast(RetainedObservations - 1),
                    new(build, profile.Model, slot, observedAt.ToUnixTimeSeconds(), actual, predicted, venue)];
                drift = actual != predicted && blocked.Add(profile);
            }

            dirty = true;
            if (canWrite)
            {
                if (drift)
                {
                    try
                    {
                        SetSessionPending(true);
                    }
                    catch (Exception ex) when (IsStorageFailure(ex))
                    {
                        NoteWriteFailure(ex);
                    }
                }
                writer ??= Task.Run(PersistAsync);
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
                matched.Select(row => (GatePrediction.PoolIndex(row.Start), row.Actual)).Distinct().Count(),
                blocked.Contains(new(build, GatePrediction.Revision)), !recoveredCleanly || writeFailed);
        }
    }

    private async Task PersistAsync()
    {
        while (true)
        {
            Ledger snapshot;
            lock (sync)
            {
                if (!dirty)
                {
                    writer = null;
                    return;
                }
                dirty = false;
                snapshot = new(LedgerVersion, (Observation[])records.Clone(), [.. blocked]);
            }

            try
            {
                lock (sync)
                    SetSessionPending(true);
                Save(snapshot);
                lock (sync)
                {
                    if (!dirty && recoveredCleanly)
                        SetSessionPending(false);
                    writeFailed = false;
                }
            }
            catch (Exception ex) when (IsStorageFailure(ex))
            {
                lock (sync)
                {
                    dirty = true;
                    NoteWriteFailure(ex);
                    if (closing)
                        return;
                }

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), shutdown.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
                {
                    // Finish any pending write before releasing the session file.
                }
            }
        }
    }

    private void Save(Ledger snapshot)
    {
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, snapshot);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private bool Load(string legacyPath, bool previouslySaved)
    {
        using var current = OpenIfPresent(path);
        if (previouslySaved && current == null)
            throw new IOException("Previously saved GATE prediction history is missing.");

        using var legacy = current == null ? OpenIfPresent(legacyPath) : null;
        var stream = current ?? legacy;
        if (stream == null)
            return false;

        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        var ledger = legacy != null
            ? new Ledger(LedgerVersion, root.Deserialize<Observation[]>()!, [])
            : root.Deserialize<Ledger>();
        if (ledger is not { Version: LedgerVersion, Records: not null, Blocked: not null }
            || ledger.Records.Any(row => row is null || !ValidProfile(row.Build, row.Model)
                || row.Start != GatePrediction.SlotAt(row.Start) || row.Actual == 0 || row.Predicted == 0)
            || ledger.Blocked.Any(profile => profile is null || !ValidProfile(profile.Build, profile.Model)))
            throw new JsonException("Invalid GATE prediction history.");

        records = ledger.Records;
        blocked.UnionWith(ledger.Blocked);
        blocked.UnionWith(records.Where(row => row.Conflicting || row.Actual != row.Predicted)
            .Select(row => new Profile(row.Build, row.Model)));
        return legacy != null;
    }

    private static FileStream? OpenIfPresent(string candidate)
    {
        try
        {
            return File.OpenRead(candidate);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private static bool ValidProfile(string build, string model) =>
        !string.IsNullOrWhiteSpace(build) && !string.IsNullOrWhiteSpace(model);

    private static bool IsStorageFailure(Exception ex) => ex is IOException or UnauthorizedAccessException;

    private void NoteWriteFailure(Exception ex)
    {
        if (!writeFailed)
            log?.Warning(ex, "Could not save local GATE prediction history. Forecast sharing is paused while saving retries.");
        writeFailed = true;
    }

    private void SetSessionPending(bool pending)
    {
        if (sessionPending == pending)
            return;
        session!.Position = 0;
        session.WriteByte(pending ? (byte)1 : (byte)0);
        session.SetLength(1);
        session.Flush(flushToDisk: true);
        sessionPending = pending;
    }

    public void Dispose()
    {
        Task? pending;
        lock (sync)
        {
            if (closing)
                return;
            closing = true;
            pending = writer;
        }

        try
        {
            shutdown.Cancel();
            pending?.GetAwaiter().GetResult();
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            log?.Warning(ex, "Could not finish saving GATE prediction history before unload.");
        }
        finally
        {
            session?.Dispose();
            shutdown.Dispose();
        }
    }
}
