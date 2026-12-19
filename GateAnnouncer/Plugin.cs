using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Chat;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.Command;
using Dalamud.Game.Text;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;

namespace GateAnnouncer;

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/gateannouncer";
    private const int RepeatDetectionWindowMs = 8000;
    private const int TalkPageTransitionMs = 2000;
    private const int CrossWorldRefreshPollMs = 100;
    private const int CrossWorldRefreshTimeoutMs = 2500;
    private const int CrossWorldZoneSettleMs = 750;
    private const int CrossWorldDiagnosticPollMs = 1000;
    private static readonly uint[] KeeperIds = [1011080, 1011084, 1011093];
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly IAddonLifecycle lifecycle;
    private readonly IChatGui chat;
    private readonly IClientState client;
    private readonly ICondition conditions;
    private readonly ICommandManager commands;
    private readonly IDataManager data;
    private readonly IFramework framework;
    private readonly IPlayerState player;
    private readonly IPluginLog log;
    private readonly ISeStringEvaluator evaluator;
    private readonly ITargetManager targets;
    private readonly ISigScanner sigScanner;
    private readonly Configuration config;
    private readonly PredictionValidation predictionValidation;
    private readonly Lazy<string> predictionGameBuild;
    private readonly Lazy<Dictionary<uint, DictionaryEntry>> forecastTitles;
    private readonly WindowSystem windows = new("GateAnnouncer");
    private readonly MainWindow window;
    private readonly HashSet<string> keeperNames;
    private GateDialogue? dialogue;
    private bool dialogueInitializationFailed;
    private KeeperConversation? conversation;
    private (KeeperConversation Previous, long Expires)? talkPageTransition;
    private Announcement? pending;
    private Announcement? forecastAnchor;
    private uint forecastContext;
    private Batch? batch;
    private TimingDiagnostics? timingDiagnostics;
    private long nextTalkRead;
    private long lastDetection;
    private long nextDestinationRefresh;
    private bool crossWorldRefreshPending = true;
    private bool crossWorldZoneRecoveryPending;
    private long crossWorldRefreshDeadline;
    private long nextCrossWorldRefreshPoll;
    private uint ownedCrossWorldAddon;
    private bool crossWorldDestinationsReady;
    private readonly CrossWorldSlotState[] lastCrossWorldSlotStates = new CrossWorldSlotState[NativeChat.CrossWorldSlotCount];
    private bool hasCrossWorldDiagnosticSample;
    private long nextCrossWorldDiagnosticPoll;
    private List<Destination> visibleDestinations = [];
    private readonly HashSet<string> submittedForPending = [];
    private string status = "Speak to a GATE Keeper for the next announcement.";

    public Plugin(IDalamudPluginInterface pluginInterface, IAddonLifecycle lifecycle, IChatGui chat,
        IClientState client, ICommandManager commands, IDataManager data, IFramework framework, IPlayerState player,
        IPluginLog log, ISeStringEvaluator evaluator, ITargetManager targets, ICondition conditions, ISigScanner sigScanner)
    {
        this.pluginInterface = pluginInterface;
        this.lifecycle = lifecycle;
        this.chat = chat;
        this.client = client;
        this.conditions = conditions;
        this.commands = commands;
        this.data = data;
        this.framework = framework;
        this.player = player;
        this.log = log;
        this.evaluator = evaluator;
        this.targets = targets;
        this.sigScanner = sigScanner;

        config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        config.MigrateHourlyHistory(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        predictionGameBuild = new(() => data.GameData.Repositories.TryGetValue("ffxiv", out var game)
            ? game.Version ?? "unknown" : "unknown");
        forecastTitles = new(() => GateDialogue.ReadForecastTitles(data, client.ClientLanguage));
        var residents = data.GetExcelSheet<ENpcResident>(client.ClientLanguage);
        keeperNames = KeeperIds.Where(residents.HasRow)
            .Select(id => GateDialogue.Normalize(residents.GetRow(id).Singular.ExtractText()))
            .Where(name => name.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);

        window = new MainWindow(this);
        windows.AddWindow(window);
        predictionValidation = new(Path.Combine(pluginInterface.GetPluginConfigDirectory(), "gate-observations.json"), log);
        commands.AddHandler(Command, new CommandInfo((_, _) => OpenWindow()) { HelpMessage = "Open GateAnnouncer." });
        pluginInterface.UiBuilder.Draw += windows.Draw;
        pluginInterface.UiBuilder.OpenMainUi += OpenWindow;
        pluginInterface.UiBuilder.OpenConfigUi += OpenWindow;
        chat.ChatMessage += OnChat;
        lifecycle.RegisterListener(AddonEvent.PostUpdate, "Talk", OnTalkUpdate);
        lifecycle.RegisterListener(AddonEvent.PostSetup, "Talk", OnTalkReset);
        lifecycle.RegisterListener(AddonEvent.PostHide, "Talk", OnTalkReset);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, "Talk", OnTalkReset);
        framework.Update += OnFrame;
        client.TerritoryChanged += OnTerritoryChanged;
        client.Logout += OnLogout;
    }

    private bool InContext => config.Enabled && client.IsLoggedIn && player.IsLoaded && player.ContentId != 0
        && (!config.GoldSaucerOnly || client.TerritoryType == GateDialogue.GoldSaucer);

    private bool TryGetDialogue(out GateDialogue catalog)
    {
        if (dialogue == null && !dialogueInitializationFailed)
        {
            try
            {
                dialogue = new GateDialogue(data, evaluator, client.ClientLanguage);
                Trace($"Loaded {dialogue.ActorPatternCount} actor patterns for {client.ClientLanguage} from {GateDialogue.Sheet}.");
            }
            catch (Exception ex)
            {
                dialogueInitializationFailed = true;
                status = "The dialogue catalog could not be loaded. See the Dalamud log.";
                log.Error(ex, "Unable to initialize the GateAnnouncer dialogue catalog.");
            }
        }
        catalog = dialogue!;
        return dialogue != null;
    }

    private ulong TargetedKeeper()
    {
        var target = targets.Target;
        if (target is not { ObjectKind: ObjectKind.EventNpc } || !KeeperIds.Contains(target.BaseId))
            target = targets.SoftTarget;
        return target is { ObjectKind: ObjectKind.EventNpc } && KeeperIds.Contains(target.BaseId)
            ? target.GameObjectId : 0;
    }

    private void OnChat(IHandleableChatMessage message)
    {
        if (!InContext || conversation is not { Completed: false } current || !current.TryBindKeeper(TargetedKeeper()))
            return;

        if (message.LogKind is XivChatType.NPCDialogue or XivChatType.NPCDialogueAnnouncements)
        {
            var name = GateDialogue.Normalize(message.OriginalSender.ExtractText());
            if (keeperNames.Contains(name))
                ReadKeeperLine(current, message.OriginalMessage.ExtractText(), $"chat:{message.LogKind}",
                    config.Diagnostics ? message.OriginalMessage.ToMacroString() : null);
            return;
        }

        // A system line has no Keeper sender. Associate it only with an event already read in this Talk session.
        if (!current.HasEvent || message.LogKind is not (XivChatType.SystemMessage or XivChatType.Notice))
            return;

        ReadKeeperLine(current, message.OriginalMessage.ExtractText(), $"chat:{message.LogKind}",
            config.Diagnostics ? message.OriginalMessage.ToMacroString() : null, clockOnly: true);
    }

    private unsafe void OnTalkUpdate(AddonEvent eventType, AddonArgs args)
    {
        var ticks = Environment.TickCount64;
        if (ticks < nextTalkRead || !InContext || args.Addon.Address == nint.Zero)
            return;

        var address = args.Addon.Address;
        var addon = (AddonTalk*)address;
        if (!addon->IsVisible)
        {
            if (conversation?.Addon == address)
                EndTalkPage();
            return;
        }
        if (!addon->IsReady)
            return;

        nextTalkRead = ticks + 200;
        var keeper = TargetedKeeper();
        Span<nint> nodes = [(nint)addon->AtkTextNode220, (nint)addon->AtkTextNode228, (nint)addon->AtkTextNode238,
            (nint)addon->AtkTextNode240, (nint)addon->AtkTextNode248];

        if (conversation?.Addon != address)
        {
            if (conversation != null)
                EndTalkPage();
            if (keeper == 0)
            {
                var hasSpeaker = false;
                foreach (var node in nodes)
                {
                    var text = ReadNode(node);
                    if (text.Length > 0 && keeperNames.Contains(GateDialogue.Normalize(text)))
                    {
                        hasSpeaker = true;
                        break;
                    }
                }
                if (!hasSpeaker)
                    return;
            }
            conversation = new KeeperConversation(address, keeper);
            Trace($"Opened Keeper Talk conversation for keeper {keeper:X}.");
        }

        var current = conversation;
        if (current.Completed || !current.TryBindKeeper(keeper) || !TryGetDialogue(out var catalog))
            return;

        string? candidate = null;
        foreach (var node in nodes)
        {
            var text = ReadNode(node);
            if (text.Length < 15)
                continue;
            candidate ??= text;
            if (catalog.TryActor(text, out _) || catalog.ParseTime(text) != null)
            {
                candidate = text;
                if (!string.Equals(text, current.LastPage, StringComparison.Ordinal))
                    break;
            }
        }
        if (candidate != null && !string.Equals(candidate, current.LastPage, StringComparison.Ordinal))
        {
            current.LastPage = candidate;
            ReadKeeperLine(current, candidate, "Talk addon", null);
        }

        static string ReadNode(nint address)
        {
            if (address == nint.Zero)
                return "";
            var node = (AtkTextNode*)address;
            return node->IsVisible() ? new ReadOnlySeStringSpan(node->NodeText.AsSpan()).ExtractText() : "";
        }
    }

    private void OnTalkReset(AddonEvent _, AddonArgs args)
    {
        if (conversation?.Addon == args.Addon.Address)
            EndTalkPage();
    }

    private void EndTalkPage()
    {
        if (conversation is { HasEvent: true, Completed: false, Keeper: not 0 } previous)
            talkPageTransition = (previous, Environment.TickCount64 + TalkPageTransitionMs);
        conversation = null;
        nextTalkRead = 0;
    }

    private void ClearConversation()
    {
        conversation = null;
        talkPageTransition = null;
        nextTalkRead = 0;
    }

    private void ReadKeeperLine(KeeperConversation current, string text, string source, string? macro, bool clockOnly = false)
    {
        if (!TryGetDialogue(out var catalog))
            return;
        var now = DateTimeOffset.UtcNow;
        var line = current.Observe(catalog, text, now, clockOnly);
        if (line == KeeperLine.Clock && talkPageTransition is { } transition
            && Environment.TickCount64 <= transition.Expires && current.TryCarryEventFrom(transition.Previous))
            Trace($"Carried the event across a Talk page reset for keeper {current.Keeper:X}.");
        if (line != KeeperLine.Other)
            talkPageTransition = null;
        if (config.Diagnostics)
            Trace($"Keeper {current.Keeper:X} {line} line ({source}): {macro ?? text}");
        if (line == KeeperLine.Other || current.Resolve(now, TimeZoneInfo.Local) is not { } match)
            return;

        var announcement = catalog.Build(match.Gate, match.StartsAt, match.Display, player.ContentId, player.CurrentWorld.RowId);
        var same = pending != null && pending.Character == announcement.Character && pending.World == announcement.World
            && pending.StartsAt == announcement.StartsAt && pending.Gate == announcement.Gate;
        var ticks = Environment.TickCount64;
        var elapsed = ticks - lastDetection;
        if (same && elapsed < RepeatDetectionWindowMs)
        {
            if (config.Diagnostics)
                TraceDispatchDecision(announcement, "Keeper", $"skipped repeat after {elapsed} ms (window {RepeatDetectionWindowMs} ms)");
            return;
        }

        lastDetection = ticks;
        if (!same)
        {
            CancelBatch("Dispatch cancelled because a newer GATE was detected.");
            submittedForPending.Clear();
        }
        else if (batch != null)
        {
            TraceDispatchDecision(announcement, "Keeper", "skipped because a dispatch is already in progress");
            return;
        }
        else if (!config.PreventDuplicates)
        {
            submittedForPending.Clear();
        }

        pending = announcement;
        if (announcement.Slot == 0)
            forecastAnchor = announcement;
        status = announcement.IsResolved ? "Ready to send." : "A required auto-translate entry could not be resolved.";
        Trace($"Matched {announcement.DetectedName} at {match.Display} ({match.StartsAt:O}), venue {match.Venue}; "
            + $"Completion group/row [{announcement.Label.Group}/{announcement.Label.Row}, {announcement.Title.Group}/{announcement.Title.Row}].");
        if (announcement.IsResolved && config.Diagnostics)
            Trace($"Announcement bytes: {Convert.ToHexString(announcement.Build().Encode())}");

        RecordPredictionObservation(match.Gate.Key, match.StartsAt, now, match.Venue);
        if (config.Automatic)
            StartBatch(automatic: true);
        else
        {
            OpenWindow();
            TraceDispatchDecision(announcement, "Keeper", "opened manual preview; automatic dispatch was not queued");
        }

        if (announcement.Slot == 0 && config.RememberHourlyPreview(new(announcement.Character, announcement.World,
                predictionGameBuild.Value, announcement.StartsAt.ToUnixTimeSeconds(), announcement.Gate.Key), now.ToUnixTimeSeconds()))
            Save();
    }

    private void RecordPredictionObservation(uint gate, DateTimeOffset startsAt, DateTimeOffset observedAt, uint venue)
    {
        try
        {
            predictionValidation.Record(predictionGameBuild.Value, startsAt, observedAt, gate, venue);
        }
        catch (Exception ex)
        {
            log.Warning(ex, "Could not record a GATE prediction observation.");
        }
    }

    private HashSet<string>? Selected => config.Destinations.GetValueOrDefault(player.ContentId);

    private bool IsAlreadySubmitted(Announcement announcement, string key) =>
        submittedForPending.Contains(key) || (config.PreventDuplicates && config.WasAnnouncementSubmitted(announcement, key));

    private List<Destination> ReadDestinations() =>
        client.IsLoggedIn && player.IsLoaded && player.ContentId != 0
            ? NativeChat.GetDestinations(player.CurrentWorld.RowId == player.HomeWorld.RowId)
            : [];

    private bool IsSelected(Destination destination) => Selected?.Contains(destination.Key) == true;

    private bool CanUse(Announcement announcement) => DispatchBlock(announcement) == null;

    private string? DispatchBlock(Announcement announcement)
    {
        if (!InAnnouncementContext(announcement))
            return "the current game context does not allow this announcement";
        if (!announcement.IsResolved)
            return "a required auto-translate entry is unavailable";
        return announcement.StartsAt <= DateTimeOffset.UtcNow ? "the scheduled start has passed" : null;
    }

    private bool InAnnouncementContext(Announcement announcement) => InContext
        && announcement.Character == player.ContentId && announcement.World == player.CurrentWorld.RowId;

    private bool CanReviewForecast(Announcement anchor) => forecastAnchor == anchor && InAnnouncementContext(anchor)
        && HourlyForecast.IsReviewWindowOpen(anchor, DateTimeOffset.UtcNow);

    private bool CanUseForecast(Announcement anchor, PredictionValidation.Progress progress) =>
        forecastAnchor == anchor && pending == anchor && CanUse(anchor)
        && HourlyForecast.IsUpcomingConfirmation(anchor, DateTimeOffset.UtcNow)
        && HourlyForecast.CanShare(anchor, predictionGameBuild.Value, progress);

    private ForecastPreview CreateForecastPreview(ForecastMode mode)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var loggedIn = client.IsLoggedIn && player.IsLoaded;
        var character = loggedIn ? player.ContentId : 0;
        var world = loggedIn ? player.CurrentWorld.RowId : 0;
        var build = predictionGameBuild.Value;
        var preview = mode == ForecastMode.Hourly
            ? ForecastPreview.Hourly(now, character, world, build, config,
                forecastAnchor is { } anchor && CanReviewForecast(anchor) ? anchor : null)
            : ForecastPreview.Upcoming(now, character, world, build);
        return preview with { Context = forecastContext };
    }

    private bool CanDispatchForecast(ForecastPreview preview, PredictionValidation.Progress progress) =>
        InContext && preview.Context == forecastContext && preview.Character == player.ContentId
        && preview.World == player.CurrentWorld.RowId && preview.GameBuild == predictionGameBuild.Value
        && (preview.Mode == ForecastMode.Hourly
            ? preview.LiveAnchor is { } anchor && CanUseForecast(anchor, progress)
            : PredictionCompatibility.SharingBlock(preview.GameBuild, progress) == null);

    private DictionaryEntry ForecastTitle(uint key) => forecastTitles.Value[key];

    private bool StartForecast(ForecastPreview preview, List<ForecastDelivery> approved)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (batch != null || approved.Count == 0 || !preview.IsFresh(now)
            || !CanDispatchForecast(preview, predictionValidation.GetProgress(predictionGameBuild.Value)))
        {
            foreach (var delivery in approved)
                TraceForecastPlan(preview, delivery.Destination, [], now, "forecast is no longer ready to send");
            return false;
        }

        var destinations = ReadDestinations();
        if (config.Diagnostics)
        {
            foreach (var destination in destinations.Where(IsSelected))
            {
                if (approved.Any(delivery => delivery.Destination.Key == destination.Key))
                    continue;
                var slots = preview.SlotsFor(config, destination.Key, now);
                var reason = !destination.Available ? "destination unavailable" : slots.Length == 0 ? null
                    : slots.Any(slot => ForecastTitle(slot.Gate).Text == null)
                        ? "auto-translate unavailable" : "destination excluded from confirmation";
                TraceForecastPlan(preview, destination, [], now, reason);
            }
        }
        var targets = new Queue<DispatchTarget>();
        foreach (var delivery in approved)
        {
            var destination = destinations.Find(entry => entry.Key == delivery.Destination.Key);
            if (destination is not { Available: true } || destination.Route != delivery.Destination.Route || !IsSelected(destination)
                || !preview.CanDispatchSlots(config, destination.Key, delivery.Slots, now)
                || delivery.Slots.Any(slot => ForecastTitle(slot.Gate).Text == null))
            {
                TraceForecastPlan(preview, delivery.Destination, [], now, "approved message or destination changed");
                nextDestinationRefresh = 0;
                return false;
            }
            targets.Enqueue(new(destination, preview.Build(delivery.Slots, ForecastTitle).Encode(), delivery.Slots));
        }
        foreach (var delivery in approved)
            TraceForecastPlan(preview, delivery.Destination, delivery.Slots, now);

        if (config.DryRun)
        {
            foreach (var delivery in approved.DistinctBy(item => preview.Text(item.Slots, key => ForecastTitle(key).Text!)))
                chat.Print(new XivChatEntry { Type = XivChatType.Echo, Message = preview.Build(delivery.Slots, ForecastTitle) });
            status = $"Dry run previewed the forecast locally for {targets.Count} channel(s).";
            return true;
        }

        batch = new Batch(targets, false, Environment.TickCount64 + 15000, Forecast: preview);
        status = $"Sending forecast to {targets.Count} channel(s)…";
        Trace($"{preview.Mode} forecast confirmed for {string.Join(", ", targets.Select(target => target.Destination.Command))}.");
        return true;
    }

    private void StartBatch(bool automatic)
    {
        var trigger = automatic ? "Keeper" : "manual";
        if (batch != null)
        {
            TraceDispatchDecision(pending, trigger, "skipped because a dispatch is already in progress");
            return;
        }
        if (pending is not { } announcement)
        {
            TraceDispatchDecision(null, trigger, "skipped because there is no pending Keeper announcement");
            return;
        }
        if (DispatchBlock(announcement) is { } block)
        {
            if (config.Diagnostics)
                TraceDispatchDecision(announcement, trigger, $"skipped because {block}");
            return;
        }

        var selectedDestinations = ReadDestinations().Where(IsSelected).ToList();
        var valid = selectedDestinations.Where(destination => destination.Available).ToList();
        if (config.Diagnostics && Selected is { } selected)
        {
            var unavailableCrossWorld = selected.Count(key => key.StartsWith("cwls:", StringComparison.Ordinal))
                - valid.Count(destination => destination.Key.StartsWith("cwls:", StringComparison.Ordinal));
            if (unavailableCrossWorld > 0)
            {
                Trace($"CWLS dispatch planning: {unavailableCrossWorld} saved CWLS destination(s) unavailable.");
                TraceCrossWorldSlots("dispatch planning", logUnchanged: true);
            }
        }
        var utcNow = DateTimeOffset.UtcNow;
        var now = utcNow.ToUnixTimeSeconds();
        var replaceWithHourly = automatic && config.AutomaticHourlyShout
            && HourlyForecast.IsUpcomingConfirmation(announcement, utcNow);
        var message = announcement.Build();
        var payload = message.Encode();
        var targets = new Queue<DispatchTarget>();
        var preview = replaceWithHourly ? CreateForecastPreview(ForecastMode.Hourly) : null;
        string? forecastBlock = null;
        if (preview != null)
        {
            var progress = predictionValidation.GetProgress(predictionGameBuild.Value);
            if (!CanDispatchForecast(preview, progress))
                forecastBlock = PredictionCompatibility.SharingBlock(preview.GameBuild, progress)
                    ?? "the live Keeper notice or prediction does not match";
            foreach (var destination in selectedDestinations.Where(destination => !destination.Available))
                TraceForecastPlan(preview, destination, [], now, "destination unavailable");
        }
        foreach (var destination in valid)
        {
            if (replaceWithHourly && config.HasCompletedHourly(announcement.Character, announcement.World,
                    destination.Key, announcement.StartsAt.ToUnixTimeSeconds()))
            {
                if (preview != null)
                    TraceForecastPlan(preview, destination, [], now, "complete Hourly already submitted");
                continue;
            }
            if (preview != null)
            {
                var slots = forecastBlock == null ? preview.AutomaticSlots(config, destination.Key, now) : [];
                if (slots.Length > 0 && slots.All(slot => ForecastTitle(slot.Gate).Text != null))
                {
                    targets.Enqueue(new(destination, preview.Build(slots, ForecastTitle).Encode(), slots, preview));
                    TraceForecastPlan(preview, destination, slots, now);
                    continue;
                }
                TraceForecastPlan(preview, destination, [], now, forecastBlock
                    ?? (slots.Length == 0 ? "no live Keeper confirmation" : "auto-translate unavailable"));
            }
            if (!IsAlreadySubmitted(announcement, destination.Key))
                targets.Enqueue(new(destination, payload));
        }
        var skipped = valid.Count - targets.Count;
        if (targets.Count == 0)
        {
            status = skipped > 0 ? "Duplicate prevented. Already submitted to every selected, available channel."
                : "Select an available destination to send.";
            TraceDispatchDecision(announcement, trigger, status);
            return;
        }
        Trace($"Dispatch requested for {string.Join(", ", targets.Select(target => target.Destination.Command))}; "
            + $"duplicate skips: {skipped}; dry run: {config.DryRun}.");
        if (config.DryRun)
        {
            if (targets.Any(target => target.AutomaticForecast == null))
                chat.Print(new XivChatEntry { Type = XivChatType.Echo, Message = message });
            foreach (var target in targets.Where(target => target.AutomaticForecast != null)
                .DistinctBy(target => Convert.ToHexString(target.Payload)))
                chat.Print(new XivChatEntry { Type = XivChatType.Echo, Message = target.AutomaticForecast!.Build(target.Slots!, ForecastTitle) });
            status = $"Dry run previewed locally for {targets.Count} channel(s).";
            TraceDispatchDecision(announcement, trigger, status);
            return;
        }

        batch = new Batch(targets, automatic, Environment.TickCount64 + 15000, Announcement: announcement);
        status = $"Sending to {targets.Count} channel(s)…";
        if (config.Diagnostics)
        {
            var forecasts = targets.Count(target => target.AutomaticForecast != null);
            TraceDispatchDecision(announcement, trigger,
                $"queued {targets.Count} channel(s), {forecasts} Hourly forecast(s) and {targets.Count - forecasts} single-GATE announcement(s)");
        }
    }

    private void OnFrame(IFramework _)
    {
        if (timingDiagnostics != null)
            SampleTiming();
        UpdateCrossWorldLinkshells();
        if (config.Diagnostics && Environment.TickCount64 >= nextCrossWorldDiagnosticPoll)
        {
            nextCrossWorldDiagnosticPoll = Environment.TickCount64 + CrossWorldDiagnosticPollMs;
            TraceCrossWorldSlots("periodic check");
        }
        if (batch is not { } active)
            return;
        if (config.DryRun || (active.Automatic && !config.Automatic)
            || (active.Announcement is { } announcement && !CanUse(announcement)))
        {
            CancelBatch("Dispatch cancelled. The announcement or settings changed.");
            return;
        }
        if (active.Forecast is { } preview
            && !CanDispatchForecast(preview, predictionValidation.GetProgress(predictionGameBuild.Value)))
        {
            CancelBatch("Forecast dispatch cancelled because the Keeper notice or prediction validation changed.");
            return;
        }

        var now = Environment.TickCount64;
        if (!NativeChat.IsReady())
        {
            if (now >= active.ChatReadyDeadline)
                CancelBatch("Dispatch stopped because native chat was unavailable.");
            return;
        }

        var target = active.Remaining.Dequeue();
        var expected = target.Destination;
        var current = ReadDestinations().Find(destination => destination.Key == expected.Key);
        var utcNow = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var plannedForecast = target.AutomaticForecast ?? active.Forecast;
        var alreadyAnnounced = target.AutomaticForecast?.HourlyAlreadySubmitted(config, expected.Key) == true
            || (active.Automatic && config.AutomaticHourlyShout && active.Announcement is { Slot: 0 } anchor
                && config.HasCompletedHourly(anchor.Character, anchor.World, expected.Key, anchor.StartsAt.ToUnixTimeSeconds()));
        if (!alreadyAnnounced && target.AutomaticForecast is { } automaticForecast
            && (!config.AutomaticHourlyShout || !CanDispatchForecast(automaticForecast, predictionValidation.GetProgress(predictionGameBuild.Value))
                || !automaticForecast.CanDispatchSlots(config, expected.Key, target.Slots!, utcNow)))
        {
            // Prediction eligibility may change before a destination is reached.
            TraceForecastPlan(automaticForecast, expected, [], utcNow, "forecast eligibility changed before submission");
            target = new(expected, active.Announcement!.Build().Encode());
        }
        var deliveryForecast = target.AutomaticForecast ?? active.Forecast;
        var blocked = current is not { Available: true } || current.Route != expected.Route || !IsSelected(current)
            ? "destination unavailable or changed" : alreadyAnnounced ? "complete Hourly already submitted"
            : deliveryForecast is { } forecast && target.Slots is { } slots
                ? forecast.CanDispatchSlots(config, expected.Key, slots, utcNow) ? null : "approved slots changed before submission"
                : IsAlreadySubmitted(active.Announcement!, expected.Key) ? "single announcement already submitted" : null;
        if (blocked != null)
        {
            active.Skipped++;
            Trace($"Skipped {expected.Command} because {blocked}.");
            if (plannedForecast != null)
                TraceForecastPlan(plannedForecast, expected, [], utcNow, blocked);
            if (expected.Key.StartsWith("cwls:", StringComparison.Ordinal))
                TraceCrossWorldSlots($"during dispatch skip for {expected.Command}", logUnchanged: true);
        }
        else
        {
            var destination = current!;
            active.ChatReadyDeadline = now + 15000;
            try
            {
                var submittedAt = Environment.TickCount64;
                NativeChat.Submit(destination.Command, target.Payload);
                active.Submitted++;
                active.FirstSubmittedAt ??= submittedAt;
                active.LastSubmittedAt = submittedAt;
                Trace(deliveryForecast != null ? $"Submitted forecast to {destination.Command} through native chat input."
                    : $"Submitted to {destination.Command} through native chat input.");
                if (deliveryForecast is { } sentForecast)
                {
                    config.RememberForecast(sentForecast, destination.Key, target.Slots!, utcNow);
                    if (target.AutomaticForecast != null)
                        submittedForPending.Add(destination.Key);
                }
                else
                    RecordSubmission(active.Announcement!, destination.Key);
                try
                {
                    Save();
                    active.HistorySaveFailed = false;
                }
                catch (Exception ex)
                {
                    active.HistorySaveFailed = true;
                    log.Error(ex, $"GateAnnouncer submitted to {destination.Command}, but could not save announcement history.");
                }
            }
            catch (Exception ex)
            {
                active.Failed++;
                log.Error(ex, $"GateAnnouncer dispatch failed for {destination.Command}.");
            }
        }

        if (active.Remaining.Count == 0)
        {
            status = (active.Forecast != null ? "Forecast. " : "") + BatchSummary(active) + ".";
            if (config.Diagnostics && active.FirstSubmittedAt is { } first)
                Trace($"{status} First-to-last native submission: {active.LastSubmittedAt - first} ms.");
            else
                Trace(status);
            batch = null;
        }
    }

    private void RecordSubmission(Announcement announcement, string destination)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var start = announcement.StartsAt.ToUnixTimeSeconds();
        submittedForPending.Add(destination);
        config.RecentSubmissions.RemoveAll(sent => sent.StartsAt <= now);
        config.RecentSubmissions.Add(new(announcement.Character, announcement.World, start, announcement.Gate.Key, destination));
    }

    private unsafe void UpdateCrossWorldLinkshells()
    {
        if (!crossWorldRefreshPending && !crossWorldZoneRecoveryPending && crossWorldRefreshDeadline == 0)
            return;

        if (!config.Enabled || !client.IsLoggedIn || !player.IsLoaded || player.ContentId == 0)
        {
            CloseOwnedCrossWorldPanel();
            return;
        }

        var now = Environment.TickCount64;
        if (now < nextCrossWorldRefreshPoll)
            return;

        nextCrossWorldRefreshPoll = now + CrossWorldRefreshPollMs;
        var agent = AgentCrossWorldLinkshell.Instance();
        if (crossWorldRefreshDeadline == 0)
        {
            if (batch != null || conversation != null || conditions[ConditionFlag.BetweenAreas]
                || conditions[ConditionFlag.BetweenAreas51] || conditions[ConditionFlag.OccupiedInEvent]
                || agent == null || !NativeChat.IsReady())
                return;

            var zoneRecovery = crossWorldZoneRecoveryPending && !crossWorldRefreshPending;
            if (agent->IsAgentActive() || agent->IsAddonShown())
            {
                crossWorldRefreshPending = false;
                crossWorldZoneRecoveryPending = false;
                TraceCrossWorldSlots("refresh skipped because native panel is already active", logUnchanged: true);
                return;
            }
            var destinations = ReadDestinations();
            var readyForUse = zoneRecovery ? SavedCrossWorldDataReady(destinations, Selected)
                : CrossWorldDataReady(destinations, Selected);
            if (readyForUse)
            {
                crossWorldRefreshPending = false;
                crossWorldZoneRecoveryPending = false;
                TraceCrossWorldSlots("refresh skipped because CWLS data is ready", logUnchanged: true);
                return;
            }
            if (!agent->IsActivatable())
                return;

            crossWorldRefreshPending = false;
            crossWorldZoneRecoveryPending = false;
            crossWorldRefreshDeadline = now + CrossWorldRefreshTimeoutMs;
            TraceCrossWorldSlots(zoneRecovery ? "before opening native panel after area change"
                : "before opening native panel for refresh", logUnchanged: true);
            agent->Show();
            ownedCrossWorldAddon = agent->GetAddonId();
            Trace("Opened the native Cross-world Linkshells panel to refresh destinations.");
            return;
        }

        var addon = agent == null ? 0 : agent->GetAddonId();
        if (ownedCrossWorldAddon != 0 && addon != ownedCrossWorldAddon)
        {
            TraceCrossWorldSlots("refresh interrupted because native addon changed", logUnchanged: true);
            CloseOwnedCrossWorldPanel();
            return;
        }

        ownedCrossWorldAddon = addon;
        var ready = agent != null && addon != 0 && agent->IsAddonReady()
            && CrossWorldDataReady(ReadDestinations(), Selected);
        // Give the native panel one more poll to settle before closing it.
        if ((ready && crossWorldDestinationsReady) || now >= crossWorldRefreshDeadline)
        {
            Trace(ready ? "Cross-world linkshell destinations refreshed."
                : "Automatic CWLS refresh reached its timeout; unverifiable destinations remain unavailable.");
            TraceCrossWorldSlots(ready ? "refresh finished with verified destinations" : "refresh timed out",
                logUnchanged: true);
            CloseOwnedCrossWorldPanel();
            return;
        }
        crossWorldDestinationsReady = ready;
    }

    private static bool CrossWorldDataReady(IReadOnlyCollection<Destination> destinations, HashSet<string>? selected) =>
        destinations.Any(destination => destination.Available && destination.Key.StartsWith("cwls:", StringComparison.Ordinal))
        && !destinations.Any(destination => destination.Key.StartsWith("cwls-unverified:", StringComparison.Ordinal))
        && SavedCrossWorldDataReady(destinations, selected);

    private static bool SavedCrossWorldDataReady(IReadOnlyCollection<Destination> destinations, HashSet<string>? selected) =>
        selected == null || selected.Where(key => key.StartsWith("cwls:", StringComparison.Ordinal))
            .All(key => destinations.Any(destination => destination.Available && destination.Key == key));

    private static bool ShouldRecheckCrossWorldAfterZone(uint territory, bool goldSaucerOnly) =>
        territory != 0 && (!goldSaucerOnly || territory == GateDialogue.GoldSaucer);

    private unsafe void CloseOwnedCrossWorldPanel()
    {
        if (crossWorldRefreshDeadline == 0)
            return;

        var addon = ownedCrossWorldAddon;
        crossWorldRefreshDeadline = 0;
        ownedCrossWorldAddon = 0;
        crossWorldDestinationsReady = false;
        nextDestinationRefresh = 0;
        if (addon == 0 || !client.IsLoggedIn)
            return;

        var agent = AgentCrossWorldLinkshell.Instance();
        if (agent != null && agent->GetAddonId() == addon && agent->IsAddonShown())
        {
            agent->Hide();
            TraceCrossWorldSlots("after hiding the native panel opened by GateAnnouncer", logUnchanged: true);
        }
    }

    private unsafe void TraceCrossWorldSlots(string reason, bool logUnchanged = false)
    {
        if (!config.Diagnostics || !client.IsLoggedIn || !player.IsLoaded || player.ContentId == 0)
            return;

        Span<CrossWorldSlotState> current = stackalloc CrossWorldSlotState[NativeChat.CrossWorldSlotCount];
        NativeChat.ReadCrossWorldSlotStates(current);
        var changed = !hasCrossWorldDiagnosticSample;
        for (var slot = 0; slot < current.Length; slot++)
            changed |= current[slot] != lastCrossWorldSlotStates[slot];
        if (!logUnchanged && !changed)
            return;

        var slots = new List<string>(current.Length);
        for (var slot = 0; slot < current.Length; slot++)
        {
            var transition = hasCrossWorldDiagnosticSample && current[slot] != lastCrossWorldSlotStates[slot]
                ? $"{lastCrossWorldSlotStates[slot]} -> {current[slot]}" : current[slot].ToString();
            slots.Add($"/cwl{slot + 1}={transition}");
        }

        var agent = AgentCrossWorldLinkshell.Instance();
        var panelShown = agent != null && agent->IsAddonShown();
        Trace($"CWLS {reason} (territory={client.TerritoryType}, panel shown={panelShown}): {string.Join(", ", slots)}.");
        current.CopyTo(lastCrossWorldSlotStates);
        hasCrossWorldDiagnosticSample = true;
    }

    private static string BatchSummary(Batch active) =>
        $"Submitted {active.Submitted}, skipped {active.Skipped}, failed {active.Failed}"
        + (active.HistorySaveFailed ? ". History could not be saved" : "");

    private void CancelBatch(string reason)
    {
        if (batch is not { } active)
            return;
        if (config.Diagnostics)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (var target in active.Remaining)
                if ((target.AutomaticForecast ?? active.Forecast) is { } preview)
                    TraceForecastPlan(preview, target.Destination, [], now, reason);
        }
        batch = null;
        status = $"{reason} {BatchSummary(active)}.";
        Trace(status);
    }

    private void OnTerritoryChanged(uint territory)
    {
        timingDiagnostics?.Reset();
        forecastContext++;
        forecastAnchor = null;
        CloseOwnedCrossWorldPanel();
        crossWorldZoneRecoveryPending = ShouldRecheckCrossWorldAfterZone(territory, config.GoldSaucerOnly);
        if (crossWorldZoneRecoveryPending)
            nextCrossWorldRefreshPoll = Environment.TickCount64 + CrossWorldZoneSettleMs;

        if (config.Diagnostics)
        {
            Trace($"CWLS area transition to {territory} (startup refresh pending={crossWorldRefreshPending}, "
                + $"saved destinations recheck pending={crossWorldZoneRecoveryPending}).");
            nextCrossWorldDiagnosticPoll = 0;
        }
        ClearConversation();
        nextDestinationRefresh = 0;
        CancelBatch("Dispatch cancelled after changing area.");
    }

    private void OnLogout(int _, int __)
    {
        OnTerritoryChanged(0);
        crossWorldRefreshPending = true;
        nextCrossWorldRefreshPoll = 0;
        nextCrossWorldDiagnosticPoll = 0;
        hasCrossWorldDiagnosticSample = false;
        dialogue = null;
        dialogueInitializationFailed = false;
        pending = null;
        submittedForPending.Clear();
        status = "Speak to a GATE Keeper for the next announcement.";
    }

    private void OpenWindow()
    {
        nextDestinationRefresh = 0;
        window.IsOpen = true;
    }

    private void Save() => pluginInterface.SavePluginConfig(config);

    private void SetTimingDiagnostics(bool enabled)
    {
        if (!enabled)
        {
            timingDiagnostics = null;
            log.Info("Timing capture disabled.");
            return;
        }
        try
        {
            timingDiagnostics = new TimingDiagnostics(predictionGameBuild.Value, sigScanner, log);
        }
        catch (Exception ex)
        {
            timingDiagnostics = null;
            log.Warning(ex, "Unable to initialize temporary timing diagnostics.");
        }
    }

    private void SampleTiming()
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            var ticks = Environment.TickCount64;
            var inSaucer = client.IsLoggedIn && player.IsLoaded && client.TerritoryType == GateDialogue.GoldSaucer;
            if (timingDiagnostics is not { } timing || !timing.ShouldSample(now, ticks, inSaucer))
                return;

            var progress = predictionValidation.GetProgress(predictionGameBuild.Value);
            timing.ObserveFrame(now, ticks, player.CurrentWorld.RowId, new(
                GatePrediction.SlotAt(now.ToUnixTimeSeconds()), pending?.StartsAt.ToUnixTimeSeconds(), pending?.Gate.Key,
                pending != null && pending.StartsAt <= now, pending == null ? "no Keeper notice" : DispatchBlock(pending),
                forecastAnchor?.StartsAt.ToUnixTimeSeconds(), forecastAnchor != null && CanUseForecast(forecastAnchor, progress),
                InContext && PredictionCompatibility.SharingBlock(predictionGameBuild.Value, progress) == null,
                batch != null, window.IsOpen, config.Automatic, config.AutomaticHourlyShout, config.DryRun));
        }
        catch (Exception ex)
        {
            timingDiagnostics = null;
            log.Warning(ex, "Temporary timing diagnostics stopped after an observation error.");
        }
    }

    private void Trace(string message)
    {
        if (config.Diagnostics)
            log.Info(message);
    }

    private void TraceDispatchDecision(Announcement? announcement, string trigger, string decision)
    {
        if (!config.Diagnostics)
            return;

        var gate = announcement == null ? "no pending GATE" : $"{announcement.DetectedName} at {announcement.StartsAt:O}";
        log.Info($"Dispatch decision ({trigger}, {gate}): automatic={config.Automatic}, hourly={config.AutomaticHourlyShout}. {decision}");
    }

    private void TraceForecastPlan(ForecastPreview preview, Destination destination, ForecastSlot[] included, long now,
        string? blocked = null)
    {
        if (!config.Diagnostics)
            return;

        var start = DateTimeOffset.FromUnixTimeSeconds(preview.Slots[0].StartsAt);
        var decisions = preview.Slots.Select(slot =>
        {
            var label = DateTimeOffset.FromUnixTimeSeconds(slot.StartsAt).ToString(":mm", System.Globalization.CultureInfo.InvariantCulture);
            if (!included.Contains(slot))
                return $"{label} excluded ({blocked ?? preview.SlotSuppression(config, destination.Key, slot, now) ?? "not selected"})";
            var covered = config.HasForecastCoverage(preview.Character, preview.World, destination.Key, slot.StartsAt, confirmed: false)
                || config.WasSingleSlotSubmitted(preview.Character, preview.World, destination.Key, slot.StartsAt);
            return covered ? $"{label} included (previously shared slot)" : $"{label} included";
        });
        log.Info($"{preview.Mode} forecast {start:O} to {destination.Command}: {string.Join(", ", decisions)}.");
    }

    public void Dispose()
    {
        batch = null;
        client.Logout -= OnLogout;
        client.TerritoryChanged -= OnTerritoryChanged;
        framework.Update -= OnFrame;
        if (crossWorldRefreshDeadline != 0)
        {
            if (framework.IsInFrameworkUpdateThread)
                CloseOwnedCrossWorldPanel();
            else
                _ = framework.RunOnFrameworkThread(CloseOwnedCrossWorldPanel);
        }
        lifecycle.UnregisterListener(OnTalkUpdate);
        lifecycle.UnregisterListener(OnTalkReset);
        chat.ChatMessage -= OnChat;
        pluginInterface.UiBuilder.OpenConfigUi -= OpenWindow;
        pluginInterface.UiBuilder.OpenMainUi -= OpenWindow;
        pluginInterface.UiBuilder.Draw -= windows.Draw;
        commands.RemoveHandler(Command);
        windows.RemoveAllWindows();
        predictionValidation.Dispose();
    }

    private sealed record ForecastDelivery(Destination Destination, ForecastSlot[] Slots);
    private readonly record struct DispatchTarget(Destination Destination, byte[] Payload, ForecastSlot[]? Slots = null,
        ForecastPreview? AutomaticForecast = null);

    private sealed class Batch(Queue<DispatchTarget> remaining, bool automatic, long readyDeadline,
        Announcement? Announcement = null, ForecastPreview? Forecast = null)
    {
        internal Announcement? Announcement { get; } = Announcement;
        internal ForecastPreview? Forecast { get; } = Forecast;
        internal Queue<DispatchTarget> Remaining { get; } = remaining;
        internal bool Automatic { get; } = automatic;
        internal long ChatReadyDeadline { get; set; } = readyDeadline;
        internal long? FirstSubmittedAt { get; set; }
        internal long LastSubmittedAt { get; set; }
        internal int Submitted { get; set; }
        internal int Skipped { get; set; }
        internal int Failed { get; set; }
        internal bool HistorySaveFailed { get; set; }
    }

    private sealed class MainWindow : Window
    {
        private const string ForecastPopup = "Forecasts";
        private static readonly string[] Digits = ["0", "1", "2", "3", "4", "5", "6", "7", "8", "9"];
        private readonly Plugin plugin;
        private readonly Lazy<Dictionary<uint, string>> scheduleNames;
        private PredictionValidation.Progress validationProgress;
        private long nextValidationRead;
        private TimeZoneInfo displayZone = TimeZoneInfo.Local;
        private long nextZoneRead;
        private ForecastPreview? forecastPreview;
        private string? forecastConfirmationError;
        private readonly HashSet<string> forecastChannels = [];

        internal MainWindow(Plugin plugin)
            : base($"GateAnnouncer {typeof(Plugin).Assembly.GetName().Version}###GateAnnouncer")
        {
            this.plugin = plugin;
            scheduleNames = new(() =>
            {
                var names = plugin.data.GetExcelSheet<GoldSaucerTextData>(plugin.client.ClientLanguage);
                return Gate.All.ToDictionary(gate => gate.Key, gate => names.TryGetRow(gate.NameRow, out var item)
                    ? item.Text.ExtractText() : $"GATE {gate.Key}");
            });
            Size = new Vector2(390, 380);
            SizeCondition = ImGuiCond.FirstUseEver;
            SizeConstraints = new WindowSizeConstraints
            {
                MinimumSize = new Vector2(320, 300),
                MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
            };
        }

        public override void Draw()
        {
            var config = plugin.config;
            var controlWidth = ImGui.GetContentRegionAvail().X;
            if (Toggle("Enabled", config.Enabled, value => config.Enabled = value) && !config.Enabled)
            {
                plugin.CancelBatch("Dispatch cancelled because GateAnnouncer was disabled.");
                plugin.ClearConversation();
            }
            if (ControlWidth("Enabled") + ControlWidth("Automatically send announcements") + ImGui.GetStyle().ItemSpacing.X <= controlWidth)
                ImGui.SameLine();
            Toggle("Automatically send announcements", config.Automatic, value => config.Automatic = value);

            var utcNow = DateTimeOffset.UtcNow;
            var ticks = Environment.TickCount64;
            if (ticks >= nextZoneRead)
            {
                displayZone = ScheduleDisplay.ReadLocalZone();
                nextZoneRead = ticks + 1000;
            }
            var announcement = plugin.pending;
            if (ticks >= plugin.nextDestinationRefresh)
            {
                plugin.visibleDestinations = plugin.ReadDestinations();
                plugin.nextDestinationRefresh = ticks + 1000;
            }

            var destinations = plugin.visibleDestinations;
            var selected = VisibleSelections(destinations, plugin.Selected);
            var availableCount = selected.Count(destination => destination.Available);
            var validCount = selected.Count(destination => destination.Available && (announcement == null
                || !plugin.IsAlreadySubmitted(announcement, destination.Key)));
            var selectedCount = selected.Count;
            var savedCount = plugin.Selected?.Count ?? 0;
            ImGui.Separator();
            if (announcement != null)
            {
                ImGui.TextDisabled("Keeper-confirmed");
                ImGui.TextWrapped(announcement.DetectedName);
                var local = TimeZoneInfo.ConvertTime(announcement.StartsAt, displayZone);
                var age = announcement.StartsAt <= utcNow ? "Started" : $"in {ScheduleDisplay.Countdown(announcement.StartsAt, utcNow)}";
                ImGui.TextUnformatted($"{local:t} local · {age}");
            }
            var singleDisabled = announcement == null || !plugin.CanUse(announcement) || plugin.batch != null || validCount == 0;
            ImGui.BeginDisabled(singleDisabled);
            var label = SendButtonLabel(config.DryRun, validCount, selectedCount);
            if (ImGui.CalcTextSize(label).X + 2 * ImGui.GetStyle().FramePadding.X > ImGui.GetContentRegionAvail().X)
                label = config.DryRun ? $"Preview locally ({validCount}/{selectedCount})" : $"Send announcement ({validCount}/{selectedCount})";
            label += "###SendAnnouncement";
            if (ImGui.Button(label, new Vector2(-1, 0)))
                plugin.StartBatch(automatic: false);
            ImGui.EndDisabled();
            var notice = AnnouncementStatus(plugin.status, announcement != null, announcement?.StartsAt <= utcNow,
                plugin.InContext, announcement?.IsResolved != false, plugin.batch != null, validCount, availableCount, savedCount);
            ImGui.TextWrapped(notice);
            DrawDestinations(destinations, selected, announcement);
            DrawForecastControls(selected);

            ImGui.Separator();
            ImGui.TextUnformatted("Predicted GATEs");
            DrawSchedule(utcNow, announcement, !singleDisabled, validCount);
            if (ImGui.CollapsingHeader("Announcement details"))
            {
                if (announcement != null)
                    DrawPreview(announcement);
                if (plugin.status != notice)
                    ImGui.TextWrapped(plugin.status);
            }

            if (ImGui.CollapsingHeader("Advanced options"))
            {
                Toggle("Use Hourly forecast for automatic :00 sends", config.AutomaticHourlyShout, value => config.AutomaticHourlyShout = value);
                Toggle("Prevent duplicates", config.PreventDuplicates, value => config.PreventDuplicates = value);
                Toggle("Only in the Gold Saucer", config.GoldSaucerOnly, value => config.GoldSaucerOnly = value);
                Toggle("Diagnostics", config.Diagnostics, value => config.Diagnostics = value);
                var timingEnabled = plugin.timingDiagnostics != null;
                if (ImGui.Checkbox("Timing diagnostics (this session)", ref timingEnabled))
                    plugin.SetTimingDiagnostics(timingEnabled);
                if (plugin.timingDiagnostics != null && ImGui.Button("Mark visible GATE activation"))
                    plugin.timingDiagnostics.MarkVisibleActivation(DateTimeOffset.UtcNow);
                Toggle("Dry run (local chat preview)", config.DryRun, value => config.DryRun = value);
                if (config.Diagnostics && announcement != null)
                {
                    DrawEntry(announcement.Label, "GATE");
                    DrawEntry(announcement.Title, "GATE name");
                }
            }
        }

        private static float ControlWidth(string label) =>
            ImGui.CalcTextSize(label).X + ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X;

        private static string AnnouncementStatus(string latest, bool hasAnnouncement, bool expired, bool inContext,
            bool resolved, bool sending, int eligible, int available, int selected)
        {
            if (sending || latest.StartsWith("Dispatch cancelled", StringComparison.Ordinal)
                || latest.StartsWith("Dispatch stopped", StringComparison.Ordinal) || latest.StartsWith("Forecast dispatch cancelled", StringComparison.Ordinal)
                || latest.Contains("History could not be saved", StringComparison.Ordinal))
                return latest;
            if (!hasAnnouncement)
                return latest;
            if (expired)
                return "The announced start time has passed.";
            if (!inContext)
                return "Sending is unavailable in the current game state.";
            if (!resolved)
                return "A required auto-translate entry could not be resolved.";
            if (available == 0)
                return selected == 0 ? "Select chat destinations to send." : "Selected destinations are unavailable.";
            if (eligible == 0)
                return latest.StartsWith("Submitted ", StringComparison.Ordinal) ? $"{latest} Already sent to available selected channels."
                    : "Already submitted to all available selected channels.";
            return latest;
        }

        private PredictionValidation.Progress ReadValidationProgress()
        {
            var ticks = Environment.TickCount64;
            if (ticks >= nextValidationRead)
            {
                validationProgress = plugin.predictionValidation.GetProgress(plugin.predictionGameBuild.Value);
                nextValidationRead = ticks + 1000;
            }
            return validationProgress;
        }

        private void DrawForecastControls(List<Destination> selected)
        {
            var style = ImGui.GetStyle();
            var available = ImGui.GetContentRegionAvail().X;
            var halfWidth = MathF.Floor((available - style.ItemSpacing.X) / 2);
            var required = MathF.Max(ImGui.CalcTextSize("Hourly forecast").X, ImGui.CalcTextSize("Upcoming GATEs").X);
            var inline = halfWidth >= required + 2 * style.FramePadding.X;
            var size = new Vector2(inline ? halfWidth : -1, 0);
            if (ImGui.Button("Hourly forecast", size))
                OpenForecast(ForecastMode.Hourly, selected);
            if (inline)
                ImGui.SameLine();
            if (ImGui.Button("Upcoming GATEs", size))
                OpenForecast(ForecastMode.Upcoming, selected);

            ImGui.SetNextWindowSizeConstraints(new Vector2(365, 0), new Vector2(540, float.MaxValue));
            if (!ImGui.BeginPopupModal(ForecastPopup, ImGuiWindowFlags.AlwaysAutoResize))
                return;

            if (forecastPreview is { } preview)
                DrawForecastPopup(preview, selected);
            ImGui.EndPopup();
        }

        private void OpenForecast(ForecastMode mode, List<Destination> selected)
        {
            forecastPreview = plugin.CreateForecastPreview(mode);
            forecastConfirmationError = null;
            forecastChannels.Clear();
            foreach (var destination in selected)
                if (destination.Available)
                    forecastChannels.Add(destination.Key);
            ImGui.OpenPopup(ForecastPopup);
        }

        private string ForecastName(uint key) => plugin.ForecastTitle(key).Text ?? scheduleNames.Value[key];

        private void DrawForecastPopup(ForecastPreview preview, List<Destination> selected)
        {
            var utcNow = DateTimeOffset.UtcNow;
            var now = utcNow.ToUnixTimeSeconds();
            var progress = ReadValidationProgress();
            var isFresh = preview.IsFresh(now);
            var canShare = isFresh && plugin.CanDispatchForecast(preview, progress);
            ImGui.TextUnformatted(preview.Mode == ForecastMode.Hourly ? "Hourly forecast" : "Next three GATEs");
            foreach (var slot in preview.Slots)
            {
                var start = DateTimeOffset.FromUnixTimeSeconds(slot.StartsAt).ToLocalTime();
                var source = preview.IsKeeperConfirmed(slot, plugin.config, plugin.pending) ? "Keeper confirmed" : "Predicted";
                ImGui.TextWrapped($"{start:g} ({start:zzz}) · {ForecastName(slot.Gate)} · {source}{(slot.StartsAt <= now ? " · Started" : "")}");
            }

            ImGui.Separator();
            var approved = new List<ForecastDelivery>();
            foreach (var destination in selected)
            {
                var slots = preview.SlotsFor(plugin.config, destination.Key, now);
                var covered = preview.Slots.Count(slot => plugin.config.HasForecastCoverage(preview.Character,
                    preview.World, destination.Key, slot.StartsAt, confirmed: false));
                var hourlySent = preview.HourlyAlreadySubmitted(plugin.config, destination.Key);
                var resolved = slots.All(slot => plugin.ForecastTitle(slot.Gate).Text != null);
                var eligible = canShare && destination.Available && slots.Length > 0 && resolved;
                var enabledForSend = forecastChannels.Contains(destination.Key);
                ImGui.PushID(destination.Command);
                ImGui.BeginDisabled(!eligible);
                if (ImGui.Checkbox($"{destination.Name} ({destination.Command})", ref enabledForSend))
                {
                    if (enabledForSend)
                        forecastChannels.Add(destination.Key);
                    else
                        forecastChannels.Remove(destination.Key);
                }
                ImGui.EndDisabled();
                ImGui.SameLine();
                ImGui.TextDisabled(hourlySent ? "Hourly already submitted" : !destination.Available ? "Unavailable"
                    : !resolved ? "Auto-translate unavailable"
                    : preview.Mode == ForecastMode.Hourly && covered > 0 ? $"{covered} previously forecast · full hour included"
                    : eligible ? $"{slots.Length} available"
                    : covered > 0 ? $"{covered} previously forecast" : canShare ? "No new slots" : "Review only");
                ImGui.PopID();

                if (eligible && enabledForSend)
                    approved.Add(new(destination, slots));
            }

            if (selected.Count == 0)
                ImGui.TextDisabled("Select chat destinations in the main window to share a forecast.");
            foreach (var group in approved.GroupBy(delivery => preview.Text(delivery.Slots, ForecastName)))
                ImGui.TextWrapped($"{string.Join(", ", group.Select(delivery => delivery.Destination.Name))}\n{group.Key}");
            if (approved.Count == 0)
                ImGui.TextWrapped(preview.Text(preview.Slots, ForecastName));

            if (!isFresh)
                ImGui.TextWrapped(preview.Mode == ForecastMode.Hourly ? "This hour has started. The forecast is available for review."
                    : "A slot has started. Refresh the preview to see the next three.");
            else if (PredictionCompatibility.SharingBlock(preview.GameBuild, progress) is { } block)
                ImGui.TextWrapped(block);
            else if (!canShare)
                ImGui.TextWrapped(preview.Mode == ForecastMode.Hourly ? "Sharing requires a fresh Keeper notice for the upcoming :00 GATE."
                    : "Sharing is unavailable in the current game state. Refresh after changing areas.");
            if (forecastConfirmationError != null)
                ImGui.TextWrapped(forecastConfirmationError);

            var sendDisabled = !canShare || approved.Count == 0 || plugin.batch != null;
            plugin.timingDiagnostics?.ObservePreview(utcNow, new(preview.Mode, preview.Slots[0].StartsAt,
                isFresh, canShare, !sendDisabled, approved.Count));
            ImGui.BeginDisabled(sendDisabled);
            if (ImGui.Button(plugin.config.DryRun ? "Preview in local chat" : $"Send forecast to {approved.Count} channel(s)"))
            {
                if (plugin.StartForecast(preview, approved))
                {
                    forecastPreview = null;
                    ImGui.CloseCurrentPopup();
                }
                else
                    forecastConfirmationError = "The forecast or channel selection changed. Review it before confirming again.";
            }
            ImGui.EndDisabled();
            ImGui.SameLine();
            if (ImGui.Button("Refresh preview"))
            {
                forecastPreview = plugin.CreateForecastPreview(preview.Mode);
                forecastConfirmationError = null;
            }
            ImGui.SameLine();
            DrawForecastCloseButton(canShare ? "Cancel" : "Close");
        }

        private void DrawForecastCloseButton(string label)
        {
            if (ImGui.Button(label))
            {
                forecastPreview = null;
                ImGui.CloseCurrentPopup();
            }
        }

        private void DrawSchedule(DateTimeOffset now, Announcement? announcement, bool singleEnabled, int eligibleDestinations)
        {
            var progress = ReadValidationProgress();
            var rows = ScheduleDisplay.Upcoming(now.ToUnixTimeSeconds(), plugin.config.ScheduleFilter, displayZone).ToArray();
            long? visibleNext = null;
            if (rows.Length == 0)
                ImGui.TextDisabled("No matching predicted GATEs in the next 24 hours.");
            else if (ImGui.BeginTable("PredictedSchedule", 3, ImGuiTableFlags.SizingStretchProp))
            {
                if (plugin.timingDiagnostics != null)
                    visibleNext = rows[0].LocalStart.ToUnixTimeSeconds();
                ImGui.TableSetupColumn("Local start", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("Local start").X);
                ImGui.TableSetupColumn("GATE", ImGuiTableColumnFlags.WidthStretch);
                var countdownWidth = 6 * Digits.Max(digit => ImGui.CalcTextSize(digit).X) + ImGui.CalcTextSize("::").X;
                ImGui.TableSetupColumn("In", ImGuiTableColumnFlags.WidthFixed, countdownWidth);
                ImGui.TableHeadersRow();
                (DateOnly Date, TimeSpan Offset)? group = null;
                foreach (var row in rows)
                {
                    if (group != ScheduleDisplay.Group(row.LocalStart))
                    {
                        group = ScheduleDisplay.Group(row.LocalStart);
                        ImGui.TableNextRow();
                        ImGui.TableSetColumnIndex(1);
                        ImGui.TextWrapped($"{row.LocalStart:ddd d MMM} · UTC{row.LocalStart:zzz}");
                    }

                    ImGui.TableNextRow();
                    ImGui.TableSetColumnIndex(0);
                    ImGui.TextUnformatted(row.LocalStart.ToString("HH:mm"));
                    ImGui.TableSetColumnIndex(1);
                    var name = scheduleNames.Value[row.Gate];
                    ImGui.TextWrapped(row.IsNext ? $"{name} · Next" : name);
                    ImGui.TableSetColumnIndex(2);
                    var countdown = ScheduleDisplay.Countdown(row.LocalStart, now);
                    var offset = ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(countdown).X;
                    if (offset > 0)
                        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + offset);
                    ImGui.TextUnformatted(countdown);
                }
                ImGui.EndTable();
            }
            plugin.timingDiagnostics?.ObserveDisplay(now, new(announcement?.StartsAt.ToUnixTimeSeconds(),
                announcement != null && announcement.StartsAt <= now, visibleNext, singleEnabled, eligibleDestinations));

            ImGui.TextWrapped($"{progress.Matched} matched · {progress.Mismatched} differed · {progress.Covered}/9 combinations");
            var build = plugin.predictionGameBuild.Value;
            if (PredictionCompatibility.SharingBlock(build, progress) is { } block)
                ImGui.TextWrapped(block);
            if (ImGui.CollapsingHeader("Prediction validation"))
            {
                ImGui.TextWrapped($"Game build {build} · Model {GatePrediction.Revision}");
                ImGui.TextWrapped($"{progress.Observed} unique observations · {progress.Conflicting} conflicting readings");
            }

            var names = scheduleNames.Value;
            if (ImGui.CollapsingHeader("GATE filters"))
            {
                for (var index = 0; index < Gate.All.Length; index++)
                {
                    var bit = 1u << index;
                    var selected = (plugin.config.ScheduleFilter & bit) != 0;
                    if (ImGui.Checkbox(names[Gate.All[index].Key], ref selected))
                    {
                        plugin.config.ScheduleFilter ^= bit;
                        plugin.Save();
                    }
                }
            }
        }

        private void DrawPreview(Announcement announcement)
        {
            if (announcement.IsResolved)
            {
                ImGui.TextUnformatted(Announcement.Prefix);
                ImGui.SameLine(0, 0);
                DrawPayload(announcement.Label.Text!);
                ImGui.SameLine(0, 0);
                ImGui.TextUnformatted(announcement.Separator);
                ImGui.SameLine(0, 0);
                DrawPayload(announcement.Title.Text!);
            }
            else
            {
                ImGui.TextWrapped("Preview unavailable because a required dictionary entry is missing.");
            }

        }

        private static void DrawPayload(string text)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.CheckMark]);
            ImGui.TextUnformatted($"[{text}]");
            ImGui.PopStyleColor();
        }

        private static void DrawEntry(DictionaryEntry entry, string label)
        {
            var status = entry.Text == null ? $"Unresolved · {label}" : $"Resolved · {entry.Text}";
            ImGui.TextWrapped($"{status} · Completion row {entry.Row}, group {entry.Group}, key {entry.Key}");
        }

        private static string SendButtonLabel(bool dryRun, int eligible, int selected)
        {
            var action = dryRun ? "Preview locally for" : "Send announcement to";
            var count = eligible == selected ? $"{selected}" : $"{eligible} of {selected}";
            var channels = selected == 1 ? "channel" : "channels";
            return $"{action} {count} selected {channels}";
        }

        private static string DestinationSummary(string names, int count, bool namesFit) =>
            namesFit && names.Length > 0 ? names : $"{count} selected";

        private static List<Destination> VisibleSelections(List<Destination> destinations, HashSet<string>? saved) =>
            saved == null ? [] : destinations.Where(destination => saved.Contains(destination.Key)).ToList();

        private void DrawDestinations(List<Destination> destinations, List<Destination> selectedDestinations, Announcement? announcement)
        {
            const string heading = "Chat destinations · ";
            var names = string.Join(", ", selectedDestinations.Select(destination => destination.Name));
            var namesFit = ImGui.CalcTextSize(heading + names).X + ImGui.GetFrameHeight() + 2 * ImGui.GetStyle().FramePadding.X
                <= ImGui.GetContentRegionAvail().X;
            var summary = DestinationSummary(names, selectedDestinations.Count, namesFit);
            if (!ImGui.CollapsingHeader($"{heading}{summary}###ChatDestinations"))
                return;
            if (destinations.Count == 0)
                ImGui.TextDisabled("Log in to select chat destinations.");
            foreach (var destination in destinations)
            {
                var selected = plugin.IsSelected(destination);
                ImGui.PushID(destination.Command);
                ImGui.BeginDisabled(!destination.Available && !selected);
                if (ImGui.Checkbox($"{destination.Name} ({destination.Command})", ref selected))
                {
                    if (!plugin.config.Destinations.TryGetValue(plugin.player.ContentId, out var keys))
                        plugin.config.Destinations[plugin.player.ContentId] = keys = [];
                    if (selected)
                        keys.Add(destination.Key);
                    else
                        keys.Remove(destination.Key);
                    plugin.Save();
                }
                ImGui.EndDisabled();
                if (selected && announcement != null && plugin.IsAlreadySubmitted(announcement, destination.Key))
                {
                    ImGui.SameLine();
                    ImGui.TextDisabled("Already sent");
                }
                ImGui.PopID();
            }

            if (plugin.crossWorldRefreshDeadline != 0)
                ImGui.TextDisabled("Refreshing cross-world linkshells…");

            var stored = plugin.Selected;
            if (plugin.crossWorldRefreshDeadline == 0 && stored != null)
            {
                var missingCount = stored.Count(key => destinations.All(destination => destination.Key != key));
                if (missingCount == 0)
                    return;

                ImGui.TextDisabled(missingCount == 1 ? "1 saved destination is unavailable." : $"{missingCount} saved destinations are unavailable.");
                if (!ImGui.SmallButton("Remove unavailable selections"))
                    return;

                stored.RemoveWhere(key => destinations.All(destination => destination.Key != key));
                plugin.Save();
            }
        }

        private bool Toggle(string label, bool current, Action<bool> set)
        {
            if (!ImGui.Checkbox(label, ref current))
                return false;
            set(current);
            plugin.Save();
            return true;
        }
    }
}
