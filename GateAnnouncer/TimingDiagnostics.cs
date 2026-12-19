using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.GoldSaucer;
using NativeFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace GateAnnouncer;

// Temporary, session-only observation of the existing timing paths.
internal sealed unsafe class TimingDiagnostics
{
    private const string VerifiedBuild = "2026.11.25.0000.0000";
    private const int BeforeSeconds = 60;
    private const int AfterSeconds = 150;
    private const int PollMs = 100;
    // The manager wrappers called by this build's native Lua IsRunningGate / IsAcceptingGate.
    // Both signatures were unique in the verified client. No guessed director flags or vtable slots.
    private const string RunningSignature = "48 83 EC 28 48 8B 49 28 48 85 C9 74 11 48 8B 01 FF 50 18 84 C0 74 07 B0 01 48 83 C4 28 C3 32 C0 48 83 C4 28 C3";
    private const string AcceptingSignature = "48 8B 49 28 48 85 C9 74 0A 48 8B 01 48 FF A0 88 09 00 00 32 C0 C3";
    private readonly IPluginLog log;
    private readonly bool nativeSupported;
    private readonly delegate* unmanaged<GoldSaucerManager*, byte> isRunning;
    private readonly delegate* unmanaged<GoldSaucerManager*, byte> isAccepting;
    private long nextPoll;
    private long? capture;
    private long? lastNetworkTime;
    private long lastClockAdvance;
    private bool clockAdvanced;
    private FrameState? lastFrame;
    private DirectorState? lastDirector;
    private ClockSource? lastSource;
    private ClockSample lastClock;
    private DateTimeOffset lastClockAt;
    private DisplayState? lastDisplay;
    private PreviewState? lastPreview;

    internal TimingDiagnostics(string build, ISigScanner scanner, IPluginLog log)
    {
        this.log = log;
        nativeSupported = build == VerifiedBuild;
        if (nativeSupported)
        {
            if (scanner.TryScanText(RunningSignature, out var running))
                isRunning = (delegate* unmanaged<GoldSaucerManager*, byte>)running;
            if (scanner.TryScanText(AcceptingSignature, out var accepting))
                isAccepting = (delegate* unmanaged<GoldSaucerManager*, byte>)accepting;
        }
        log.Info($"Timing capture enabled. Build {build}; native clock supported={nativeSupported}; "
            + $"IsRunningGate resolved={isRunning != null}; IsAcceptingGate resolved={isAccepting != null}.");
    }

    internal static long? CaptureSlot(long now)
    {
        var current = GatePrediction.SlotAt(now);
        if (now - current <= AfterSeconds)
            return current;
        var next = current + GatePrediction.SlotSeconds;
        return next - now <= BeforeSeconds ? next : null;
    }

    internal bool ShouldSample(DateTimeOffset now, long ticks, bool inSaucer)
    {
        var slot = inSaucer ? CaptureSlot(now.ToUnixTimeSeconds()) : null;
        if (slot != capture)
        {
            Reset();
            capture = slot;
        }
        if (slot == null || ticks < nextPoll)
            return false;
        nextPoll = ticks + PollMs;
        return true;
    }

    internal void Reset()
    {
        capture = null;
        nextPoll = 0;
        lastNetworkTime = null;
        clockAdvanced = false;
        lastFrame = null;
        lastDirector = null;
        lastSource = null;
        lastClock = default;
        lastClockAt = default;
        lastDisplay = null;
        lastPreview = null;
    }

    internal void ObserveFrame(DateTimeOffset now, long ticks, uint world, FrameState state)
    {
        var clock = ReadClock(now, ticks);
        lastClock = clock;
        lastClockAt = now;
        var director = ReadDirector();
        if (state == lastFrame && director == lastDirector && clock.Source == lastSource)
            return;

        lastFrame = state;
        lastDirector = director;
        lastSource = clock.Source;
        var slot = capture!.Value;
        log.Info($"{Prefix(now, clock, now, slot)} frame world={world} instance={director.Instance} "
            + $"current-slot={FormatSlot(state.CurrentSlot)} next-slot={FormatSlot(state.CurrentSlot + GatePrediction.SlotSeconds)} "
            + $"keeper-start={FormatSlot(state.KeeperStart)} keeper-gate={state.KeeperGate} keeper-started={state.KeeperStarted} "
            + $"single-block={state.SingleBlock ?? "none"} hourly-anchor={FormatSlot(state.HourlyStart)} "
            + $"hourly-eligible={state.HourlyEligible} upcoming-context-eligible={state.UpcomingEligible} "
            + $"batch={state.HasBatch} main-window-open={state.WindowOpen} automatic={state.Automatic} "
            + $"automatic-hourly={state.AutomaticHourly} dry-run={state.DryRun} "
            + $"director-present={director.Present} native-gate={director.Gate} position={director.Position} "
            + $"running={director.Running} accepting={director.Accepting} sequence={director.Sequence} flags={director.Flags:X} "
            + $"marker={director.MarkerIcon}/{director.MarkerLevel} director-start={director.Start} "
            + $"director-end={director.End} gate-end={director.GateEnd}.");
    }

    internal void ObserveDisplay(DateTimeOffset now, DisplayState state)
    {
        var slot = CaptureSlot(now.ToUnixTimeSeconds());
        if (capture != slot || slot == null || state == lastDisplay)
            return;
        lastDisplay = state;
        log.Info($"{Prefix(now, lastClock, lastClockAt, slot.Value)} display "
            + $"keeper-start={FormatSlot(state.KeeperStart)} started-indicator={state.Started} "
            + $"first-visible-prediction={FormatSlot(state.VisibleNext)} single-button-enabled={state.SingleEnabled} "
            + $"eligible-destinations={state.EligibleDestinations}.");
    }

    internal void ObservePreview(DateTimeOffset now, PreviewState state)
    {
        var slot = CaptureSlot(now.ToUnixTimeSeconds());
        if (capture != slot || slot == null || state == lastPreview)
            return;
        lastPreview = state;
        log.Info($"{Prefix(now, lastClock, lastClockAt, slot.Value)} preview "
            + $"mode={state.Mode} first={FormatSlot(state.First)} fresh={state.Fresh} can-share={state.CanShare} "
            + $"send-button-enabled={state.SendEnabled} approved-destinations={state.Approved}.");
    }

    internal void MarkVisibleActivation(DateTimeOffset now)
    {
        if (capture is { } slot && CaptureSlot(now.ToUnixTimeSeconds()) == slot)
            log.Info($"{Prefix(now, lastClock, lastClockAt, slot)} user-marked visible GATE activation.");
    }

    private ClockSample ReadClock(DateTimeOffset now, long ticks)
    {
        if (!nativeSupported)
            return new(null, null, ClockSource.UnsupportedBuild);
        var framework = NativeFramework.Instance();
        if (framework == null)
            return new(null, null, ClockSource.Unavailable);
        var proxy = framework->IsNetworkModuleInitialized ? framework->NetworkModuleProxy : null;
        var network = proxy == null ? null : proxy->NetworkModule;
        var serverTime = NativeFramework.GetServerTime();
        if (network == null)
        {
            lastNetworkTime = null;
            clockAdvanced = false;
            return new(serverTime, null, ClockSource.WindowsFallback);
        }
        var game = GameMain.Instance();
        if (game == null || !game->ConnectedToZone)
        {
            lastNetworkTime = null;
            clockAdvanced = false;
            return new(serverTime, network->CurrentDeviceTimeMillis, ClockSource.NetworkDisconnected);
        }
        if (lastNetworkTime != serverTime)
        {
            clockAdvanced = lastNetworkTime is { } previous && serverTime > previous;
            lastNetworkTime = serverTime;
            lastClockAdvance = ticks;
        }
        var source = ClassifyNetworkClock(serverTime, now.ToUnixTimeSeconds(), clockAdvanced, ticks - lastClockAdvance);
        return new(serverTime, network->CurrentDeviceTimeMillis, source);
    }

    // Valid means a plausible, advancing sample from the connected network module.
    // It does not establish synchronization with the GATE scheduler.
    internal static ClockSource ClassifyNetworkClock(long serverTime, long localTime, bool advanced, long timeSinceAdvance) =>
        serverTime <= 0 || serverTime < localTime - 86400 || serverTime > localTime + 86400 ? ClockSource.Invalid
        : timeSinceAdvance > 3000 ? ClockSource.NetworkStale
        : advanced ? ClockSource.NetworkAdvancing : ClockSource.NetworkUnverified;

    private DirectorState ReadDirector()
    {
        if (!nativeSupported)
            return default;
        var game = GameMain.Instance();
        if (game == null || !game->ConnectedToZone)
            return default;
        var framework = NativeFramework.Instance();
        var proxy = framework == null || !framework->IsNetworkModuleInitialized ? null : framework->NetworkModuleProxy;
        short? instance = proxy == null || proxy->NetworkModule == null ? null : proxy->GetCurrentInstance();
        var manager = GoldSaucerManager.Instance();
        if (manager == null || manager->CurrentGFateDirector == null)
            return new(Instance: instance);
        var director = manager->CurrentGFateDirector;
        return new(instance, true, (byte)director->GateType, (byte)director->GatePositionType,
            isRunning == null ? null : isRunning(manager) != 0, isAccepting == null ? null : isAccepting(manager) != 0,
            director->Sequence, (uint)director->Flags, director->MapMarkerIconId, director->MapMarkerLevelId,
            director->DirectorStartTimestamp, director->DirectorEndTimestamp, director->EndTimestamp);
    }

    private static string Prefix(DateTimeOffset now, ClockSample clock, DateTimeOffset sampledAt, long slot) =>
        FormattableString.Invariant($"Timing utc={now:O} server-sampled-at={sampledAt:O} server-epoch={clock.Seconds} native-ms={clock.NativeMillis} clock-source={clock.Source} server-valid={clock.Source == ClockSource.NetworkAdvancing} nominal={FormatSlot(slot)} predicted-key={GatePrediction.Predict(slot)}");

    private static string FormatSlot(long? slot) => slot is { } start ? DateTimeOffset.FromUnixTimeSeconds(start).ToString("O") : "none";

    internal enum ClockSource { UnsupportedBuild, Unavailable, WindowsFallback, NetworkDisconnected,
        Invalid, NetworkUnverified, NetworkStale, NetworkAdvancing }
    private readonly record struct ClockSample(long? Seconds, int? NativeMillis, ClockSource Source);
    private readonly record struct DirectorState(short? Instance = null, bool Present = false, byte Gate = 0,
        byte Position = 0, bool? Running = null, bool? Accepting = null, byte Sequence = 0, uint Flags = 0,
        uint MarkerIcon = 0, uint MarkerLevel = 0, long Start = 0, long End = 0, int GateEnd = 0);
    internal readonly record struct FrameState(long CurrentSlot, long? KeeperStart, uint? KeeperGate, bool KeeperStarted,
        string? SingleBlock, long? HourlyStart, bool HourlyEligible, bool UpcomingEligible, bool HasBatch,
        bool WindowOpen, bool Automatic, bool AutomaticHourly, bool DryRun);
    internal readonly record struct DisplayState(long? KeeperStart, bool Started, long? VisibleNext, bool SingleEnabled,
        int EligibleDestinations);
    internal readonly record struct PreviewState(ForecastMode Mode, long First, bool Fresh, bool CanShare, bool SendEnabled, int Approved);
}
