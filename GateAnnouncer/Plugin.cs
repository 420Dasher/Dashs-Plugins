using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Chat;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.Command;
using Dalamud.Game.Text;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;

namespace GateAnnouncer;

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/gateannouncer";
    private const int PairWindowMs = 8000;
    private const int SendIntervalMs = 1250;
    private static readonly uint[] KeeperIds = [1011080, 1011084, 1011093];
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly IAddonLifecycle lifecycle;
    private readonly IChatGui chat;
    private readonly IClientState client;
    private readonly ICommandManager commands;
    private readonly IDataManager data;
    private readonly IFramework framework;
    private readonly IPlayerState player;
    private readonly IPluginLog log;
    private readonly ISeStringEvaluator evaluator;
    private readonly ITargetManager targets;
    private readonly Configuration config;
    private readonly WindowSystem windows = new("GateAnnouncer");
    private readonly MainWindow window;
    private readonly HashSet<string> keeperNames;
    private GateDialogue? dialogue;
    private bool dialogueInitializationFailed;
    private ActorEvidence? actor;
    private TimeEvidence? time;
    private Announcement? pending;
    private Batch? batch;
    private string? lastTalkBody;
    private long nextTalkRead;
    private long lastDetection;
    private long nextSend;
    private long nextDestinationRefresh;
    private List<Destination> visibleDestinations = [];
    private readonly HashSet<string> submittedForPending = [];
    private string status = "Speak to a GATE Keeper for the next announcement.";

    public Plugin(IDalamudPluginInterface pluginInterface, IAddonLifecycle lifecycle, IChatGui chat,
        IClientState client, ICommandManager commands, IDataManager data, IFramework framework, IPlayerState player,
        IPluginLog log, ISeStringEvaluator evaluator, ITargetManager targets)
    {
        this.pluginInterface = pluginInterface;
        this.lifecycle = lifecycle;
        this.chat = chat;
        this.client = client;
        this.commands = commands;
        this.data = data;
        this.framework = framework;
        this.player = player;
        this.log = log;
        this.evaluator = evaluator;
        this.targets = targets;

        config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        var residents = data.GetExcelSheet<ENpcResident>(client.ClientLanguage);
        keeperNames = KeeperIds.Where(residents.HasRow)
            .Select(id => GateDialogue.Normalize(residents.GetRow(id).Singular.ExtractText()))
            .Where(name => name.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);

        window = new MainWindow(this);
        windows.AddWindow(window);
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
        if (!InContext)
            return;

        if (message.LogKind is XivChatType.NPCDialogue or XivChatType.NPCDialogueAnnouncements)
        {
            var name = GateDialogue.Normalize(message.OriginalSender.ExtractText());
            if (keeperNames.Contains(name))
                ReadActor(message.OriginalMessage.ExtractText(), TargetedKeeper(), $"chat:{message.LogKind}",
                    message.OriginalMessage.ToMacroString());
            return;
        }

        var isSystem = message.LogKind is XivChatType.SystemMessage or XivChatType.Notice;
        if (!isSystem && !config.Diagnostics)
            return;

        var keeper = TargetedKeeper();
        var ticks = Environment.TickCount64;
        if (keeper == 0 && (actor == null || ticks - actor.Received > PairWindowMs))
            return;
        if (!TryGetDialogue(out var catalog))
            return;

        var text = message.OriginalMessage.ExtractText();
        var reading = catalog.ParseTime(text);
        if (!isSystem)
        {
            if (reading != null)
                Trace($"GATE time text appeared under unexpected chat kind {message.LogKind}: {message.OriginalMessage.ToMacroString()}");
            return;
        }
        if (reading is not { } parsed)
        {
            if (config.Diagnostics && (keeper != 0 || lastTalkBody != null))
                Trace($"Unmatched system line ({message.LogKind}) near the GATE Keeper: {message.OriginalMessage.ToMacroString()}");
            return;
        }

        Trace($"System line ({message.LogKind}, keeper {keeper:X}): {message.OriginalMessage.ToMacroString()}");
        time = new(parsed.Venue, parsed.Hour, parsed.Minute, parsed.Display, keeper, ticks, DateTimeOffset.UtcNow);
        TryPair();
    }

    private unsafe void OnTalkUpdate(AddonEvent eventType, AddonArgs args)
    {
        var ticks = Environment.TickCount64;
        if (ticks < nextTalkRead || !InContext || args.Addon.Address == nint.Zero)
            return;

        var keeper = TargetedKeeper();
        var addon = (AddonTalk*)args.Addon.Address;
        if (!addon->IsVisible || !addon->IsReady)
            return;

        nextTalkRead = ticks + 200;
        Span<nint> nodes = [(nint)addon->AtkTextNode220, (nint)addon->AtkTextNode228, (nint)addon->AtkTextNode238,
            (nint)addon->AtkTextNode240, (nint)addon->AtkTextNode248];

        var hasSpeaker = false;
        foreach (var address in nodes)
        {
            var text = ReadNode(address);
            if (text.Length > 0 && keeperNames.Contains(GateDialogue.Normalize(text)))
            {
                hasSpeaker = true;
                break;
            }
        }

        if (!hasSpeaker && keeper == 0)
            return;

        if (!TryGetDialogue(out var catalog))
            return;

        string? candidate = null;
        foreach (var address in nodes)
        {
            var text = ReadNode(address);
            if (text.Length < 15)
                continue;
            candidate ??= text;
            if (catalog.TryActor(text, out _))
            {
                candidate = text;
                break;
            }
        }
        if (candidate != null && !string.Equals(candidate, lastTalkBody, StringComparison.Ordinal))
        {
            lastTalkBody = candidate;
            ReadActor(candidate, keeper, "Talk addon", null);
        }

        static string ReadNode(nint address)
        {
            if (address == nint.Zero)
                return "";
            var node = (AtkTextNode*)address;
            return node->IsVisible() ? new ReadOnlySeStringSpan(node->NodeText.AsSpan()).ExtractText() : "";
        }
    }

    private void OnTalkReset(AddonEvent _, AddonArgs args) => lastTalkBody = null;

    private void ReadActor(string text, ulong keeper, string source, string? macro)
    {
        if (config.Diagnostics)
        {
            var baseId = targets.Target?.BaseId ?? targets.SoftTarget?.BaseId ?? 0;
            Trace($"Actor line ({source}, target base {baseId}, keeper {keeper:X}): {macro ?? text}");
        }
        if (!TryGetDialogue(out var catalog) || !catalog.TryActor(text, out var reading))
        {
            // A GATE in progress or any other dialogue invalidates an older unmatched actor line.
            actor = null;
            return;
        }
        actor = new(reading.Gate, reading.Venue, keeper, Environment.TickCount64);
        Trace($"Upcoming GATE actor choice {reading.Gate.DialogueChoice}, venue {reading.Venue}. Waiting for matching clock text.");
        TryPair();
    }

    private void TryPair()
    {
        if (actor is not { } a || time is not { } t || dialogue == null)
            return;
        if (Math.Abs(a.Received - t.Received) > PairWindowMs || a.Venue != t.Venue
            || (a.Keeper != 0 && t.Keeper != 0 && a.Keeper != t.Keeper))
        {
            Trace($"Dialogue lines did not pair. Actor venue {a.Venue}, time venue {t.Venue}, "
                + $"actor keeper {a.Keeper:X}, time keeper {t.Keeper:X}, interval {Math.Abs(a.Received - t.Received)} ms.");
            return;
        }

        actor = null;
        time = null;
        var start = GateDialogue.ResolveStart(t.Hour, t.Minute, t.ObservedAt, TimeZoneInfo.Local);
        if (start is not { } startUtc || startUtc <= DateTimeOffset.UtcNow || !a.Gate.Slots.Contains(startUtc.Minute))
        {
            Trace($"Rejected actor choice {a.Gate.DialogueChoice}, clock {t.Display}, venue {t.Venue}, candidate UTC {start:O}.");
            return;
        }

        var announcement = dialogue.Build(a.Gate, startUtc, t.Display, player.ContentId, player.CurrentWorld.RowId);
        var same = pending != null && pending.Character == announcement.Character && pending.World == announcement.World
            && pending.StartsAt == announcement.StartsAt && pending.Gate == announcement.Gate;
        var ticks = Environment.TickCount64;
        if (same && ticks - lastDetection < PairWindowMs)
            return;

        lastDetection = ticks;
        if (!same)
        {
            CancelBatch("Dispatch cancelled because a newer GATE was detected.");
            submittedForPending.Clear();
        }
        else if (batch != null)
        {
            return;
        }
        else if (!config.PreventDuplicates)
        {
            submittedForPending.Clear();
        }

        pending = announcement;
        status = announcement.IsResolved ? "Ready to send." : "A required auto-translate entry could not be resolved.";
        Trace($"Matched {announcement.DetectedName} at {t.Display} ({startUtc:O}), venue {t.Venue}; "
            + $"Completion [{announcement.Label.Group}/{announcement.Label.Key}, {announcement.Title.Group}/{announcement.Title.Key}].");
        if (announcement.IsResolved && config.Diagnostics)
            Trace($"Announcement bytes: {Convert.ToHexString(announcement.Build().Encode())}");

        if (config.Automatic)
            StartBatch(automatic: true);
        else
            OpenWindow();
    }

    private HashSet<string>? Selected => config.Destinations.GetValueOrDefault(player.ContentId);

    private bool IsAlreadySubmitted(Announcement announcement, string key) =>
        submittedForPending.Contains(key) || (config.PreventDuplicates && config.RecentSubmissions.Any(sent =>
            sent.Character == announcement.Character && sent.World == announcement.World && sent.Gate == announcement.Gate.Key
            && sent.StartsAt == announcement.StartsAt.ToUnixTimeSeconds() && sent.Destination == key));

    private List<Destination> ReadDestinations() =>
        client.IsLoggedIn && player.IsLoaded && player.ContentId != 0
            ? NativeChat.GetDestinations(player.CurrentWorld.RowId == player.HomeWorld.RowId)
            : [];

    private bool IsSelected(Destination destination) => Selected?.Contains(destination.Key) == true;

    private bool CanUse(Announcement announcement) => InContext && announcement.IsResolved
        && announcement.Character == player.ContentId && announcement.World == player.CurrentWorld.RowId
        && announcement.StartsAt > DateTimeOffset.UtcNow;

    private void StartBatch(bool automatic)
    {
        if (batch != null || pending is not { } announcement || !CanUse(announcement))
            return;

        var valid = ReadDestinations().Where(destination => destination.Available && IsSelected(destination)).ToList();
        var unsent = valid.Where(destination => !IsAlreadySubmitted(announcement, destination.Key)).ToList();
        var skipped = valid.Count - unsent.Count;
        if (unsent.Count == 0)
        {
            status = skipped > 0 ? "Duplicate prevented. Already submitted to every selected, available channel."
                : "Select an available destination to send.";
            Trace(status);
            return;
        }

        var message = announcement.Build();
        Trace($"Dispatch requested for {string.Join(", ", unsent.Select(destination => destination.Command))}; "
            + $"duplicate skips: {skipped}; dry run: {config.DryRun}.");
        if (config.DryRun)
        {
            chat.Print(new XivChatEntry { Type = XivChatType.Echo, Message = message });
            status = $"Dry run previewed locally for {unsent.Count} channel(s).";
            return;
        }

        batch = new Batch(announcement, new Queue<Destination>(unsent), message.Encode(), automatic,
            Environment.TickCount64 + 15000);
        status = $"Sending to {unsent.Count} channel(s)…";
    }

    private void OnFrame(IFramework _)
    {
        if (batch is not { } active)
            return;
        if (!CanUse(active.Announcement) || config.DryRun || (active.Automatic && !config.Automatic))
        {
            CancelBatch("Dispatch cancelled. The announcement or settings changed.");
            return;
        }

        var now = Environment.TickCount64;
        if (now < nextSend)
            return;
        if (!NativeChat.IsReady())
        {
            if (now >= active.ChatReadyDeadline)
                CancelBatch("Dispatch stopped because native chat was unavailable.");
            return;
        }

        var expected = active.Remaining.Dequeue();
        var current = ReadDestinations().Find(destination => destination.Key == expected.Key);
        if (current is not { Available: true } || current.Route != expected.Route || !IsSelected(current)
            || IsAlreadySubmitted(active.Announcement, current.Key))
        {
            active.Skipped++;
            Trace($"Skipped {expected.Command} because the destination changed, became unavailable or was already submitted.");
        }
        else
        {
            nextSend = now + SendIntervalMs;
            active.ChatReadyDeadline = nextSend + 15000;
            try
            {
                NativeChat.Submit(current.Command, active.Payload);
                active.Submitted++;
                submittedForPending.Add(current.Key);
                var announcement = active.Announcement;
                config.RecentSubmissions.RemoveAll(sent => sent.StartsAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                config.RecentSubmissions.Add(new(announcement.Character, announcement.World,
                    announcement.StartsAt.ToUnixTimeSeconds(), announcement.Gate.Key, current.Key));
                Save();
                Trace($"Submitted to {current.Command} through native chat input.");
            }
            catch (Exception ex)
            {
                active.Failed++;
                log.Error(ex, $"GateAnnouncer dispatch failed for {current.Command}.");
            }
        }

        if (active.Remaining.Count == 0)
        {
            status = BatchSummary(active) + ".";
            Trace(status);
            batch = null;
        }
    }

    private static string BatchSummary(Batch active) =>
        $"Submitted {active.Submitted}, skipped {active.Skipped}, failed {active.Failed}";

    private void CancelBatch(string reason)
    {
        if (batch is not { } active)
            return;
        batch = null;
        status = $"{reason} {BatchSummary(active)}.";
        Trace(status);
    }

    private void OnTerritoryChanged(uint _)
    {
        actor = null;
        time = null;
        lastTalkBody = null;
        nextDestinationRefresh = 0;
        CancelBatch("Dispatch cancelled after changing area.");
    }

    private void OnLogout(int _, int __)
    {
        OnTerritoryChanged(0);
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
    private void Trace(string message)
    {
        if (config.Diagnostics)
            log.Info(message);
    }

    public void Dispose()
    {
        batch = null;
        client.Logout -= OnLogout;
        client.TerritoryChanged -= OnTerritoryChanged;
        framework.Update -= OnFrame;
        lifecycle.UnregisterListener(OnTalkUpdate);
        lifecycle.UnregisterListener(OnTalkReset);
        chat.ChatMessage -= OnChat;
        pluginInterface.UiBuilder.OpenConfigUi -= OpenWindow;
        pluginInterface.UiBuilder.OpenMainUi -= OpenWindow;
        pluginInterface.UiBuilder.Draw -= windows.Draw;
        commands.RemoveHandler(Command);
        windows.RemoveAllWindows();
    }

    private sealed record ActorEvidence(Gate Gate, uint Venue, ulong Keeper, long Received);
    private sealed record TimeEvidence(uint Venue, int Hour, int Minute, string Display, ulong Keeper, long Received,
        DateTimeOffset ObservedAt);

    private sealed class Batch(Announcement announcement, Queue<Destination> remaining, byte[] payload,
        bool automatic, long readyDeadline)
    {
        internal Announcement Announcement { get; } = announcement;
        internal Queue<Destination> Remaining { get; } = remaining;
        internal byte[] Payload { get; } = payload;
        internal bool Automatic { get; } = automatic;
        internal long ChatReadyDeadline { get; set; } = readyDeadline;
        internal int Submitted { get; set; }
        internal int Skipped { get; set; }
        internal int Failed { get; set; }
    }

    private sealed class MainWindow : Window
    {
        private readonly Plugin plugin;

        internal MainWindow(Plugin plugin)
            : base($"GateAnnouncer {typeof(Plugin).Assembly.GetName().Version}###GateAnnouncer")
        {
            this.plugin = plugin;
            Size = new Vector2(430, 390);
            SizeCondition = ImGuiCond.FirstUseEver;
            SizeConstraints = new WindowSizeConstraints
            {
                MinimumSize = new Vector2(350, 240),
                MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
            };
        }

        public override void Draw()
        {
            var config = plugin.config;
            if (Toggle("Enabled", config.Enabled, value => config.Enabled = value) && !config.Enabled)
            {
                plugin.CancelBatch("Dispatch cancelled because GateAnnouncer was disabled.");
                plugin.actor = null;
                plugin.time = null;
            }
            Toggle("Automatically send announcements", config.Automatic, value => config.Automatic = value);

            var announcement = plugin.pending;
            if (announcement != null)
                DrawPreview(announcement);

            var now = Environment.TickCount64;
            if (now >= plugin.nextDestinationRefresh)
            {
                plugin.visibleDestinations = plugin.ReadDestinations();
                plugin.nextDestinationRefresh = now + 1000;
            }

            var destinations = plugin.visibleDestinations;
            ImGui.Separator();
            DrawDestinations(destinations);
            var selected = destinations.Where(plugin.IsSelected).ToList();
            var availableCount = selected.Count(destination => destination.Available);
            var validCount = selected.Count(destination => destination.Available && (announcement == null
                || !plugin.IsAlreadySubmitted(announcement, destination.Key)));
            ImGui.TextWrapped(selected.Count == 0 ? "No destinations selected."
                : string.Join(", ", selected.Select(destination => destination.Available
                    ? destination.Name : $"{destination.Name} (unavailable)")));

            ImGui.BeginDisabled(announcement == null || !plugin.CanUse(announcement) || plugin.batch != null || validCount == 0);
            var label = config.DryRun ? $"Preview locally for {validCount} selected channel(s)"
                : $"Send announcement to {validCount} selected channel(s)";
            if (ImGui.Button(label, new Vector2(-1, 0)))
                plugin.StartBatch(automatic: false);
            ImGui.EndDisabled();

            var expired = announcement != null && announcement.StartsAt <= DateTimeOffset.UtcNow;
            ImGui.TextWrapped(plugin.status);
            if (expired)
                ImGui.TextDisabled("The announced start time has passed.");
            else if (announcement != null && availableCount > 0 && validCount == 0)
                ImGui.TextDisabled("This GATE was already submitted to the selected channels.");
            if (announcement != null && !expired && !plugin.InContext)
                ImGui.TextDisabled("Sending is unavailable in the current game state.");

            if (ImGui.CollapsingHeader("Options"))
            {
                Toggle("Prevent duplicates", config.PreventDuplicates, value => config.PreventDuplicates = value);
                Toggle("Only in the Gold Saucer", config.GoldSaucerOnly, value => config.GoldSaucerOnly = value);
                Toggle("Diagnostics", config.Diagnostics, value => config.Diagnostics = value);
                Toggle("Dry run (local chat preview)", config.DryRun, value => config.DryRun = value);
            }
        }

        private void DrawPreview(Announcement announcement)
        {
            ImGui.Separator();
            ImGui.TextUnformatted($"{announcement.DetectedName} · {announcement.DisplayTime} (Earth Time)");
            if (announcement.IsResolved)
            {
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

            if (ImGui.TreeNode("Verify auto-translate entries"))
            {
                DrawEntry(announcement.Label, "GATE");
                DrawEntry(announcement.Title, "GATE name");
                ImGui.TreePop();
            }
        }

        private static void DrawPayload(string text)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.CheckMark]);
            ImGui.TextUnformatted($"[{text}]");
            ImGui.PopStyleColor();
        }

        private void DrawEntry(DictionaryEntry entry, string label)
        {
            var status = entry.Text == null ? $"Unresolved · {label}" : $"Resolved · {entry.Text}";
            if (plugin.config.Diagnostics)
                status += $" · Completion {entry.Row} · {entry.Group}/{entry.Key}";
            ImGui.TextWrapped(status);
        }

        private void DrawDestinations(List<Destination> destinations)
        {
            if (!ImGui.TreeNode("Chat destinations"))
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
                ImGui.PopID();
            }

            var stored = plugin.Selected;
            if (stored != null && stored.Any(key => destinations.All(destination => destination.Key != key)))
            {
                ImGui.TextDisabled("Some saved destinations are unavailable.");
                if (ImGui.SmallButton("Remove unavailable selections"))
                {
                    stored.RemoveWhere(key => destinations.All(destination => destination.Key != key));
                    plugin.Save();
                }
            }
            ImGui.TreePop();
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
