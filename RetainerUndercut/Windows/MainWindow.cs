using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using RetainerUndercut.Models;
using RetainerUndercut.Services;

namespace RetainerUndercut.Windows;

public sealed class MainWindow : Window
{
    private static readonly string DisplayVersion = typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "unknown";

    private readonly RetainerListingScanner scanner;
    private readonly SingleListingMarketCheck marketCheck;
    private readonly AutoRetainerUndercutRunner autoRunner;
    private readonly MultiRetainerUndercutRunner multiRunner;
    private readonly Configuration configuration;

    private string matchlistInput = string.Empty;
    private string matchlistFeedback = string.Empty;
    private (uint ItemId, bool IsHq)? ruleToOpen;
    private Vector2? resizeStartSize;

    public MainWindow(
        RetainerListingScanner scanner,
        SingleListingMarketCheck marketCheck,
        AutoRetainerUndercutRunner autoRunner,
        MultiRetainerUndercutRunner multiRunner,
        Configuration configuration)
        : base($"Retainer Undercut - v{DisplayVersion}###RetainerUndercutMain")
    {
        this.scanner = scanner;
        this.marketCheck = marketCheck;
        this.autoRunner = autoRunner;
        this.multiRunner = multiRunner;
        this.configuration = configuration;

        Size = new Vector2(480, 240);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void Draw()
    {
        var fittingPaused = TrackManualResize();
        DrawActiveRun();

        var wideLayout = false;
        float? contentBottom = null;
        if (ImGui.BeginTabBar("##RetainerUndercutMainTabs"))
        {
            if (ImGui.BeginTabItem("Home"))
            {
                wideLayout = DrawRunAndPreviewTab();
                contentBottom = ImGui.GetCursorPosY();
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem($"Item Rules ({configuration.ItemRules.Count})###ItemRulesTab"))
            {
                wideLayout = true;
                DrawItemRulesTab();
                contentBottom = ImGui.GetCursorPosY();
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("Settings"))
            {
                wideLayout = true;
                DrawPricingAndMatchlistTab();
                contentBottom = ImGui.GetCursorPosY();
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }

        // EndTabBar can reserve the previous tab's height during a switch.
        if (!fittingPaused && configuration.AutoFitDashboard && contentBottom is { } bottom)
            FitDashboard(wideLayout, bottom);
    }

    private bool TrackManualResize()
    {
        var docked = ImGui.IsWindowDocked();
        if (!configuration.AutoFitDashboard || docked)
        {
            resizeStartSize = null;
            return docked;
        }

        var size = ImGui.GetWindowSize();
        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && IsOverWindowResizeHandle(size))
            resizeStartSize = size;

        if (resizeStartSize is not { } startSize)
            return false;

        var holdingResize = ImGui.IsMouseDown(ImGuiMouseButton.Left);
        if (!holdingResize)
            resizeStartSize = null;

        if (Vector2.DistanceSquared(size, startSize) > 1f)
        {
            configuration.AutoFitDashboard = false;
            configuration.Save();
            resizeStartSize = null;
            return true;
        }

        return holdingResize;
    }

    private static bool IsOverWindowResizeHandle(Vector2 size)
    {
        var cursor = ImGui.GetMouseCursor();
        if (cursor is not (ImGuiMouseCursor.ResizeEw or ImGuiMouseCursor.ResizeNs or
            ImGuiMouseCursor.ResizeNwse or ImGuiMouseCursor.ResizeNesw) ||
            !ImGui.IsWindowHovered(ImGuiHoveredFlags.RootAndChildWindows | ImGuiHoveredFlags.AllowWhenBlockedByActiveItem))
            return false;

        // A table column can also request a resize cursor. Require the outer window edge.
        var mouse = ImGui.GetMousePos() - ImGui.GetWindowPos();
        var tolerance = ImGui.GetFrameHeight();
        return MathF.Min(MathF.Abs(mouse.X), MathF.Abs(mouse.X - size.X)) <= tolerance ||
            MathF.Min(MathF.Abs(mouse.Y), MathF.Abs(mouse.Y - size.Y)) <= tolerance;
    }

    private static void FitDashboard(bool wideLayout, float contentBottom)
    {
        var display = ImGui.GetIO().DisplaySize;
        var padding = ImGui.GetStyle().WindowPadding;
        var preferredWidth = (wideLayout ? 680f : 480f) * (ImGui.GetFontSize() / 14f);
        var contentHeight = contentBottom + padding.Y;
        var target = new Vector2(
            MathF.Min(MathF.Ceiling(preferredWidth), MathF.Max(1f, display.X - 24f)),
            MathF.Min(MathF.Ceiling(contentHeight), MathF.Max(1f, display.Y - 48f)));

        if (Vector2.DistanceSquared(ImGui.GetWindowSize(), target) > 1f)
            ImGui.SetWindowSize(target, ImGuiCond.Always);
    }

    private void DrawActiveRun()
    {
        if (multiRunner.IsRunning)
        {
            var mode = multiRunner.DryRunMode ? "Preview" : "Applying prices";
            DrawActiveRunStatus(
                $"{mode} · All enabled retainers · {multiRunner.CurrentRetainerNumber}/{multiRunner.TotalRetainers} · " +
                $"{multiRunner.CurrentRetainerName} · {FormatDuration(multiRunner.RunElapsed)}",
                multiRunner.DryRunMode,
                multiRunner.RequestStop);
        }
        else if (autoRunner.IsRunning)
        {
            var mode = autoRunner.DryRunMode ? "Preview" : "Applying prices";
            DrawActiveRunStatus(
                $"{mode} · {autoRunner.RetainerName} · {autoRunner.CurrentNumber}/{autoRunner.TotalItems} · " +
                $"{autoRunner.CurrentItemName} · {FormatDuration(autoRunner.RunElapsed)}",
                autoRunner.DryRunMode,
                autoRunner.RequestStop);
        }
        else if (marketCheck.IsBusy)
        {
            ImGui.TextUnformatted("Checking a listing");
            ImGui.Separator();
        }
    }

    private static void DrawActiveRunStatus(string status, bool dryRun, Action requestStop)
    {
        if (ImGui.Button(dryRun ? "Stop Preview##stop_run" : "EMERGENCY STOP##stop_run"))
            requestStop();

        ImGui.SameLine();
        ImGui.TextWrapped(status);
        ImGui.Separator();
    }

    private bool DrawRunAndPreviewTab()
    {
        if (!multiRunner.IsRunning && !autoRunner.IsRunning)
            DrawRunControls();

        ImGui.Spacing();
        var wideLayout = DrawLatestRun();

        ImGui.Spacing();
        if (ImGui.CollapsingHeader(
                $"Manage retainers · {multiRunner.EnabledRetainerCount}/{multiRunner.AvailableRetainers.Count} enabled###manage_retainers"))
        {
            wideLayout = true;
            DrawRetainerOverview();
        }

        return DrawLatestRunChanges() || wideLayout;
    }

    private void DrawRunControls()
    {
        var retainersLoaded = multiRunner.AvailableRetainers.Count > 0;
        var allCanStart = retainersLoaded && multiRunner.CanStartAll;
        var allStatus = allCanStart
            ? $"Ready · {multiRunner.EnabledRetainerCount} retainers · {multiRunner.EnabledListingCount} listings"
            : multiRunner.StartBlockReason;

        if (!retainersLoaded)
            allStatus = "Open the Summoning Bell retainer list, then refresh.";

        DrawRunScope("All enabled retainers", allStatus, allCanStart, allRetainers: true);
        if (!retainersLoaded)
        {
            if (ImGui.SmallButton("Refresh retainers##refresh_empty"))
                multiRunner.RefreshRetainers();
        }

        ImGui.Spacing();
        var currentBlockReason = GetCurrentRetainerBlockReason();
        var currentTitle = scanner.SellListVisible && scanner.ActiveRetainerId != 0
            ? $"Current retainer · {scanner.ActiveRetainerName}"
            : "Current retainer";
        DrawRunScope(
            currentTitle,
            currentBlockReason ?? $"Ready · {scanner.Listings.Count} listings",
            currentBlockReason is null,
            allRetainers: false);
    }

    private string? GetCurrentRetainerBlockReason()
    {
        if (multiRunner.IsRunning || autoRunner.IsRunning || marketCheck.IsBusy)
            return "Wait for the active pricing operation.";
        if (!scanner.SellListVisible)
            return "Open a retainer's sell list.";
        if (!scanner.MarketContainerLoaded || !scanner.UiOrderMappingReady)
            return "Waiting for the sell list to finish loading.";
        if (scanner.Listings.Count == 0)
            return "No listed items.";
        if (multiRunner.AvailableRetainers.Count == 0)
            return "Refresh the retainers from the Summoning Bell.";
        return null;
    }

    private void DrawRunScope(string title, string status, bool canStart, bool allRetainers)
    {
        var availableWidth = ImGui.GetContentRegionAvail().X;
        ImGui.TextWrapped(title);
        if (ImGui.CalcTextSize(title).X + ImGui.GetStyle().ItemSpacing.X + ImGui.CalcTextSize(status).X <= availableWidth)
            ImGui.SameLine();
        ImGui.TextWrapped(status);

        ImGui.PushID(allRetainers ? "all" : "current");
        ImGui.BeginDisabled(!canStart);
        ImGui.PushStyleVar(ImGuiStyleVar.ButtonTextAlign, new Vector2(0.5f));
        const string previewLabel = "Run Preview";
        const string applyLabel = "Apply Prices";
        var style = ImGui.GetStyle();
        var buttonSize = new Vector2(
            MathF.Max(ImGui.CalcTextSize(previewLabel).X, ImGui.CalcTextSize(applyLabel).X) + 2f * style.FramePadding.X,
            ImGui.GetFrameHeight());
        var fitSideBySide = 2f * buttonSize.X + style.ItemSpacing.X <= ImGui.GetContentRegionAvail().X;
        var preview = ImGui.Button(previewLabel, buttonSize);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Check listings without changing prices.");
        if (fitSideBySide)
            ImGui.SameLine();
        var apply = ImGui.Button(applyLabel, buttonSize);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Start a live repricing run for this scope.");
        ImGui.PopStyleVar();
        ImGui.EndDisabled();
        ImGui.PopID();

        if (!preview && !apply)
            return;

        if (allRetainers)
            multiRunner.Start(dryRun: preview);
        else
            autoRunner.Start(dryRun: preview);
    }

    private void DrawRetainerOverview()
    {
        ImGui.BeginDisabled(multiRunner.IsRunning || autoRunner.IsRunning);
        if (ImGui.SmallButton("Refresh retainers##refresh_manage"))
            multiRunner.RefreshRetainers();
        ImGui.EndDisabled();

        if (multiRunner.AvailableRetainers.Count == 0)
        {
            ImGui.TextDisabled("Open the Summoning Bell retainer list, then refresh.");
            return;
        }

        if (!multiRunner.IsRunning)
        {
            if (ImGui.SmallButton("Enable all"))
                multiRunner.SetAllAvailableRetainersEnabled(true);
            ImGui.SameLine();
            if (ImGui.SmallButton("Disable all"))
                multiRunner.SetAllAvailableRetainersEnabled(false);
            ImGui.SameLine();
            ImGui.TextDisabled($"{multiRunner.EnabledRetainerCount} enabled | {multiRunner.EnabledListingCount} listings in next run");
        }

        if (ImGui.BeginTable("##RetainerOverview", 4,
                ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("Run", ImGuiTableColumnFlags.WidthFixed, 52);
            ImGui.TableSetupColumn("Retainer", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Listings", ImGuiTableColumnFlags.WidthFixed, 85);
            ImGui.TableSetupColumn("Last result", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableHeadersRow();

            ulong changedRetainerId = 0;
            var changedEnabled = false;

            foreach (var retainer in multiRunner.AvailableRetainers)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();

                var enabled = retainer.Enabled;
                if (multiRunner.IsRunning)
                    ImGui.BeginDisabled();
                if (ImGui.Checkbox($"##retainer_enabled_{retainer.RetainerId:X}", ref enabled) && enabled != retainer.Enabled)
                {
                    changedRetainerId = retainer.RetainerId;
                    changedEnabled = enabled;
                }
                if (multiRunner.IsRunning)
                    ImGui.EndDisabled();

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(retainer.Name);
                if (string.Equals(multiRunner.CurrentRetainerName, retainer.Name, StringComparison.Ordinal) && multiRunner.IsRunning)
                {
                    ImGui.SameLine();
                    ImGui.TextDisabled("<- active");
                }

                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{retainer.MarketItemCount}/20");

                ImGui.TableNextColumn();
                var summary = multiRunner.Summaries.LastOrDefault(x => string.Equals(x.Name, retainer.Name, StringComparison.Ordinal));
                if (summary.Name is null)
                {
                    ImGui.TextDisabled("-");
                }
                else if (summary.WasEmpty)
                {
                    ImGui.TextDisabled("EMPTY / skipped");
                }
                else
                {
                    ImGui.TextWrapped(BuildRetainerSummary(summary, multiRunner.DryRunMode));
                }
            }

            if (changedRetainerId != 0)
                multiRunner.SetRetainerEnabled(changedRetainerId, changedEnabled);

            ImGui.EndTable();
        }
    }

    private bool DrawLatestRun()
    {
        if (PreferMultiRunAsLatest() &&
            (multiRunner.IsRunning || multiRunner.TotalRetainers > 0 || multiRunner.Summaries.Count > 0))
        {
            var changes = multiRunner.DryRunMode
                ? multiRunner.TotalWouldChange
                : multiRunner.TotalChanged;

            var protectedCount =
                multiRunner.TotalMatchlistProtected +
                multiRunner.TotalSafetyFloor +
                multiRunner.TotalMaxDropBlocked +
                multiRunner.TotalOutlierBlocked +
                multiRunner.TotalPriceRecoveryBlocked +
                multiRunner.TotalIgnoredByRule;

            var problems =
                multiRunner.TotalMarketThrottled +
                multiRunner.TotalMissingListings +
                multiRunner.TotalSkippedFailed;

            DrawLatestRunHeading("All enabled retainers", multiRunner.IsRunning, multiRunner.DryRunMode);

            DrawSimpleRunSummary(
                multiRunner.TotalListingsChecked,
                changes,
                multiRunner.TotalAlreadyCheapest,
                protectedCount,
                problems,
                multiRunner.DryRunMode);

            ImGui.TextWrapped(multiRunner.Status);
            return DrawListingResults(multiRunner.PreviewResults, multiRunner.DryRunMode);
        }

        if (autoRunner.IsRunning ||
            autoRunner.TotalItems > 0 ||
            autoRunner.PreviewResults.Count > 0)
        {
            var changes = autoRunner.DryRunMode
                ? autoRunner.WouldChangeCount
                : autoRunner.ChangedCount;

            var protectedCount =
                autoRunner.MatchlistProtectedCount +
                autoRunner.SafetyFloorCount +
                autoRunner.MaxDropBlockedCount +
                autoRunner.OutlierBlockedCount +
                autoRunner.PriceRecoveryBlockedCount +
                autoRunner.IgnoredByRuleCount;

            var problems =
                autoRunner.MarketThrottledCount +
                autoRunner.MissingListingCount +
                autoRunner.FailedSkippedCount;

            DrawLatestRunHeading("Current retainer", autoRunner.IsRunning, autoRunner.DryRunMode);

            DrawSimpleRunSummary(
                autoRunner.ProcessedItemsCount,
                changes,
                autoRunner.AlreadyCheapestCount,
                protectedCount,
                problems,
                autoRunner.DryRunMode);

            ImGui.TextWrapped(autoRunner.Status);
            return DrawListingResults(autoRunner.PreviewResults, autoRunner.DryRunMode);
        }

        ImGui.Separator();
        ImGui.TextUnformatted("Latest run");
        ImGui.TextDisabled("Run a preview to review prices before applying changes.");
        return false;
    }

    private static void DrawSimpleRunSummary(
        int checkedCount,
        int changeCount,
        int alreadyGood,
        int protectedCount,
        int problems,
        bool preview)
    {
        if (!ImGui.BeginTable(
                "##SimpleRunSummary",
                5,
                ImGuiTableFlags.SizingStretchSame))
            return;

        ImGui.TableNextRow();

        DrawSimpleSummaryCell("Checked", checkedCount);
        DrawSimpleSummaryCell(preview ? "Would change" : "Changed", changeCount);
        DrawSimpleSummaryCell("Already cheapest", alreadyGood);
        DrawSimpleSummaryCell("Protected", protectedCount);
        DrawSimpleSummaryCell("Problems", problems);

        ImGui.EndTable();
    }

    private static void DrawSimpleSummaryCell(string label, int value)
    {
        ImGui.TableNextColumn();
        ImGui.TextWrapped(label);
        ImGui.TextUnformatted(value.ToString("N0"));
    }

    private static void DrawLatestRunHeading(string scope, bool running, bool preview)
    {
        ImGui.Separator();
        var mode = preview ? "Preview" : "Apply Prices";
        ImGui.TextWrapped($"{(running ? "Current run" : "Latest run")} · {mode} · {scope}");
    }

    private bool DrawListingResults(IReadOnlyList<DryRunPreviewResult> results, bool preview)
    {
        if (results.Count == 0)
        {
            ImGui.TextDisabled("No listing decisions yet.");
            return false;
        }

        var firstGroup = true;
        var tableVisible = false;
        foreach (var group in results.GroupBy(x => x.RetainerName))
        {
            var wouldChange = group.Count(x => x.WouldChange);
            var protectedCount = group.Count(x => x.MatchlistProtected || x.SafetyFloorProtected || x.MaxDropBlocked || x.OutlierBlocked || x.PriceRecoveryBlocked);
            var changeDetail = preview ? $" · {wouldChange} would change" : string.Empty;
            var label = $"{group.Key} · {group.Count()} checked{changeDetail} · {protectedCount} protected###preview_{group.Key}";
            var expanded = ImGui.CollapsingHeader(label, firstGroup ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None);
            firstGroup = false;
            if (!expanded)
                continue;

            tableVisible = true;
            DrawSuggestionTable(group.ToArray(), group.Key);
            ImGui.Spacing();
        }

        return tableVisible;
    }

    private static string BuildRetainerSummary(RetainerRunSummary summary, bool dryRun)
    {
        var parts = new List<string> { $"{summary.Listings} checked" };
        if (dryRun)
        {
            if (summary.WouldChange > 0) parts.Add($"{summary.WouldChange} would change");
        }
        else if (summary.Changed > 0) parts.Add($"{summary.Changed} changed");
        if (summary.AlreadyCheapest > 0) parts.Add($"{summary.AlreadyCheapest} cheapest");
        if (summary.NoCompetitor > 0) parts.Add($"{summary.NoCompetitor} no competitor");
        if (summary.MatchlistProtected > 0) parts.Add($"{summary.MatchlistProtected} matchlist");
        if (summary.SafetyFloor > 0) parts.Add($"{summary.SafetyFloor} floor");
        if (summary.MaxDropBlocked > 0) parts.Add($"{summary.MaxDropBlocked} max-drop");
        if (summary.OutlierBlocked > 0) parts.Add($"{summary.OutlierBlocked} outlier");
        if (summary.PriceRecovered > 0) parts.Add(dryRun ? $"{summary.PriceRecovered} would recover" : $"{summary.PriceRecovered} recovered");
        if (summary.PriceRecoveryBlocked > 0) parts.Add($"{summary.PriceRecoveryBlocked} recovery blocked");
        if (summary.IgnoredByRule > 0) parts.Add($"{summary.IgnoredByRule} ignored");
        if (summary.MarketThrottled > 0) parts.Add($"{summary.MarketThrottled} throttled");
        if (summary.MissingListings > 0) parts.Add($"{summary.MissingListings} missing");
        if (summary.SkippedFailed > 0) parts.Add($"{summary.SkippedFailed} failed");
        if (summary.Retries > 0) parts.Add($"{summary.Retries} retries");
        return string.Join(" | ", parts);
    }

    private bool DrawLatestRunChanges()
    {
        if (!ImGui.CollapsingHeader("Run history###Latest run changes"))
            return false;

        ImGui.TextDisabled("Last 5 completed runs, grouped by retainer.");
        if (configuration.RunHistory.Count == 0)
        {
            ImGui.TextDisabled("No completed run history yet.");
            return false;
        }

        for (var runIndex = 0; runIndex < configuration.RunHistory.Count; runIndex++)
        {
            var run = configuration.RunHistory[runIndex];
            var finished = run.FinishedAtUtc.ToLocalTime();
            var mode = run.DryRun ? "DRY" : "LIVE";
            var actionCount = run.DryRun ? run.WouldChange : run.Changed;
            var runLabel = $"{finished:yyyy-MM-dd HH:mm:ss} | {mode} | {run.Scope} | {run.Checked} checked | {actionCount} {(run.DryRun ? "would change" : "changed")}##history_run_{runIndex}_{run.FinishedAtUtc.UtcDateTime.Ticks}";
            var flags = runIndex == 0 ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None;
            if (!ImGui.CollapsingHeader(runLabel, flags))
                continue;

            ImGui.TextWrapped($"Duration {FormatDuration(TimeSpan.FromMilliseconds(run.DurationMilliseconds))} | {(run.DryRun ? "would recover" : "recovered")} {run.PriceRecovered} | recovery blocked {run.PriceRecoveryBlocked} | outlier blocked {run.OutlierBlocked}");
            foreach (var retainer in run.Retainers)
            {
                var retainerLabel = $"{retainer.RetainerName} - {retainer.Changes.Count} recorded change(s)/decision(s)##history_retainer_{runIndex}_{retainer.RetainerName}";
                if (!ImGui.CollapsingHeader(retainerLabel, runIndex == 0 ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None))
                    continue;

                if (retainer.Changes.Count == 0)
                {
                    ImGui.TextDisabled("No changed or safety-blocked listings on this retainer.");
                    continue;
                }

                DrawRunHistoryChangeTable(retainer.Changes, $"{runIndex}_{retainer.RetainerName}");
            }
        }

        return true;
    }

    private static void DrawRunHistoryChangeTable(IReadOnlyList<RunChangeRecord> changes, string id)
    {
        if (!ImGui.BeginTable(
                $"##RunHistoryChanges_{id}",
                6,
                ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.SizingStretchProp))
            return;

        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 2.0f);
        ImGui.TableSetupColumn("Before", ImGuiTableColumnFlags.WidthFixed, 90);
        ImGui.TableSetupColumn("After / proposed", ImGuiTableColumnFlags.WidthFixed, 105);
        ImGui.TableSetupColumn("Difference", ImGuiTableColumnFlags.WidthFixed, 90);
        ImGui.TableSetupColumn("What happens", ImGuiTableColumnFlags.WidthStretch, 1.3f);
        ImGui.TableSetupColumn("Reason", ImGuiTableColumnFlags.WidthStretch, 2.3f);
        ImGui.TableHeadersRow();

        foreach (var change in changes)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn(); ImGui.TextUnformatted($"{change.ItemName}{(change.IsHq ? " HQ" : string.Empty)}");
            ImGui.TableNextColumn(); ImGui.TextUnformatted($"{change.PreviousPrice:N0}");
            ImGui.TableNextColumn(); ImGui.TextUnformatted(change.ResultPrice is { } result ? $"{result:N0}" : "-");
            ImGui.TableNextColumn();
            if (change.ResultPrice is { } resultPrice)
            {
                var difference = (long)resultPrice - (long)change.PreviousPrice;
                ImGui.TextUnformatted($"{difference:+#,0;-#,0;0}");
            }
            else
            {
                ImGui.TextDisabled("-");
            }
            ImGui.TableNextColumn(); ImGui.TextUnformatted(change.Decision);
            ImGui.TableNextColumn(); ImGui.TextWrapped(change.Reason);
        }

        ImGui.EndTable();
    }

    private void DrawSuggestionTable(IReadOnlyList<DryRunPreviewResult> results, string id)
    {
        if (!ImGui.BeginTable(
                $"##SuggestionTable_{id}",
                4,
                ImGuiTableFlags.Borders |
                ImGuiTableFlags.RowBg |
                ImGuiTableFlags.ScrollY |
                ImGuiTableFlags.Resizable |
                ImGuiTableFlags.SizingStretchProp,
                new Vector2(0, Math.Min(330f, 46f + (results.Count * 26f)))))
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 2.2f);
        ImGui.TableSetupColumn("Current", ImGuiTableColumnFlags.WidthFixed, 95);
        ImGui.TableSetupColumn("New", ImGuiTableColumnFlags.WidthFixed, 95);
        ImGui.TableSetupColumn("Result", ImGuiTableColumnFlags.WidthStretch, 1.6f);
        ImGui.TableHeadersRow();

        foreach (var result in results)
        {
            var resolved = configuration.ResolveItemPricing(result.ItemId, result.IsHq);

            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(
                $"{result.ItemName}{(result.IsHq ? " HQ" : string.Empty)}");

            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{result.CurrentPrice:N0}");

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(
                result.ProposedPrice is { } proposed
                    ? $"{proposed:N0}"
                    : "-");

            ImGui.TableNextColumn();
            ImGui.TextWrapped(BuildDecisionLabel(result));

            if (ImGui.IsItemHovered())
            {
                ImGui.BeginTooltip();

                if (result.LowestCompetitorPrice is { } competitor)
                    ImGui.TextUnformatted($"Cheapest eligible market price: {competitor:N0}");

                ImGui.TextWrapped(
                    resolved.Ignore
                        ? "Item rule: Do not touch"
                        : resolved.HasItemRule
                            ? $"Item rule: {resolved.RuleSummary}"
                            : $"Pricing: {resolved.PricingModeLabel}");

                if (!string.IsNullOrWhiteSpace(result.Reason))
                    ImGui.TextWrapped(result.Reason);

                ImGui.EndTooltip();
            }
        }

        ImGui.EndTable();
    }
    private static string BuildDecisionLabel(DryRunPreviewResult result)
    {
        if (result.PriceRecoveryBlocked)
            return "Keep price - raise too large";
        if (result.PriceRecovery && result.WouldChange)
            return "Raise price safely";
        if (result.OutlierBlocked)
            return "Keep price - suspicious market";
        if (result.MaxDropBlocked)
            return "Keep price - drop too large";
        if (result.MatchlistProtected && result.WouldChange)
            return "Match protected seller";
        if (result.MatchlistProtected)
            return "Already matches protected seller";
        if (result.SafetyFloorProtected && result.WouldChange)
            return "Lower to minimum price";
        if (result.SafetyFloorProtected)
            return "Minimum price protected";
        if (result.WouldChange)
            return "Lower price";
        return "Keep current price";
    }

    private void DrawItemRulesTab()
    {
        ImGui.TextUnformatted($"Saved rules · {configuration.ItemRules.Count}");
        DrawConfiguredRulesEditor();
        ImGui.Separator();
        DrawCurrentRetainerRuleTable();
    }

    private void DrawCurrentRetainerRuleTable()
    {
        var editingLocked = multiRunner.IsRunning || autoRunner.IsRunning || marketCheck.IsBusy;
        var currentItems = scanner.Listings
            .Where(x => x.ItemId != 0)
            .GroupBy(x => (x.ItemId, x.IsHq))
            .Select(x => x.First())
            .OrderBy(x => x.ItemName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.IsHq)
            .ToArray();

        if (currentItems.Length == 0)
        {
            ImGui.TextDisabled("Open a retainer sell list to see its items here.");
            return;
        }

        ImGui.TextWrapped($"Listings on {scanner.ActiveRetainerName} · {currentItems.Length} item and quality entries");

        if (ImGui.BeginTable("##CurrentRuleItems", 4,
                ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable,
                new Vector2(0, Math.Min(310f, 46f + (currentItems.Length * 28f)))))
        {
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch, 2f);
            ImGui.TableSetupColumn("Current", ImGuiTableColumnFlags.WidthFixed, 90);
            ImGui.TableSetupColumn("Rule", ImGuiTableColumnFlags.WidthStretch, 2f);
            ImGui.TableSetupColumn("Action", ImGuiTableColumnFlags.WidthFixed, 105);
            ImGui.TableHeadersRow();

            foreach (var listing in currentItems)
            {
                var existing = configuration.FindItemRule(listing.ItemId, listing.IsHq);
                var resolved = configuration.ResolveItemPricing(listing.ItemId, listing.IsHq);

                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextWrapped($"{listing.ItemName} {(listing.IsHq ? "HQ" : "NQ")}");
                ImGui.TextDisabled($"Item #{listing.ItemId}");

                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{listing.UnitPrice:N0}");

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(existing is null ? "Uses Settings" : existing.Ignore ? "Ignore" : "Custom");
                if (!resolved.Ignore)
                    ImGui.TextWrapped(resolved.HasItemRule ? resolved.RuleSummary : resolved.PricingModeLabel);

                ImGui.TableNextColumn();
                ImGui.PushID($"listing_rule_{listing.ItemId}_{listing.IsHq}");
                ImGui.BeginDisabled(editingLocked);
                if (ImGui.SmallButton(existing is null ? "Customize" : "Edit rule"))
                {
                    if (existing is null)
                        configuration.GetOrCreateItemRule(listing.ItemId, listing.IsHq, listing.ItemName);
                    ruleToOpen = (listing.ItemId, listing.IsHq);
                }
                ImGui.EndDisabled();
                ImGui.PopID();
            }

            ImGui.EndTable();
        }
    }

    private void DrawConfiguredRulesEditor()
    {
        var editingLocked = multiRunner.IsRunning || autoRunner.IsRunning || marketCheck.IsBusy;

        if (configuration.ItemRules.Count == 0)
        {
            ImGui.TextDisabled("No custom item rules yet.");
            return;
        }

        if (editingLocked)
            ImGui.BeginDisabled();

        ItemPricingRule? removeRule = null;
        foreach (var rule in configuration.ItemRules.ToArray())
        {
            var resolved = configuration.ResolveItemPricing(rule.ItemId, rule.IsHq);
            var state = rule.Ignore ? "Do not touch" : resolved.RuleSummary;
            var treeLabel = $"{rule.ItemName} {(rule.IsHq ? "HQ" : "NQ")} · {state}###item_rule_{rule.ItemId}_{rule.IsHq}";
            var openRequested = ruleToOpen == (rule.ItemId, rule.IsHq);
            if (openRequested)
            {
                ImGui.SetNextItemOpen(true, ImGuiCond.Always);
                ruleToOpen = null;
            }

            if (!ImGui.CollapsingHeader(treeLabel))
                continue;
            if (openRequested)
                ImGui.SetScrollHereY(0f);

            ImGui.TextWrapped("Enabled overrides apply to this item and quality. Other values use Settings.");

            var ignore = rule.Ignore;
            if (ImGui.Checkbox($"Do not touch this item##ignore_{rule.ItemId}_{rule.IsHq}", ref ignore))
            {
                rule.Ignore = ignore;
                configuration.Save();
            }
            ImGui.TextDisabled("When enabled, the item is skipped before Compare Prices is opened.");

            ImGui.Spacing();
            var overridePricing = rule.OverridePricing;
            if (ImGui.Checkbox($"Use a different undercut for this item##pricing_override_{rule.ItemId}_{rule.IsHq}", ref overridePricing))
            {
                rule.OverridePricing = overridePricing;
                configuration.Save();
            }
            if (rule.OverridePricing)
            {
                if (ImGui.Button($"Fixed gil##rule_fixed_{rule.ItemId}_{rule.IsHq}"))
                {
                    rule.PricingMode = UndercutPricingMode.FixedAmount;
                    configuration.Save();
                }
                ImGui.SameLine();
                if (ImGui.Button($"Percentage##rule_percent_{rule.ItemId}_{rule.IsHq}"))
                {
                    rule.PricingMode = UndercutPricingMode.Percentage;
                    configuration.Save();
                }
                ImGui.SameLine();
                if (rule.PricingMode == UndercutPricingMode.FixedAmount)
                {
                    var amount = rule.FixedUndercutAmount;
                    ImGui.SetNextItemWidth(110f);
                    if (ImGui.InputInt($"gil below##rule_amount_{rule.ItemId}_{rule.IsHq}", ref amount, 1, 10))
                    {
                        rule.FixedUndercutAmount = Math.Clamp(amount, 1, 999_999_999);
                        configuration.Save();
                    }
                }
                else
                {
                    var percentage = rule.PercentageUndercut;
                    ImGui.SetNextItemWidth(90f);
                    if (ImGui.InputInt($"% below##rule_pct_{rule.ItemId}_{rule.IsHq}", ref percentage, 1, 5))
                    {
                        rule.PercentageUndercut = Math.Clamp(percentage, 1, 99);
                        configuration.Save();
                    }
                }
                ImGui.TextDisabled("This replaces the global undercut amount for this item only.");
            }

            ImGui.Spacing();
            var overrideFloor = rule.OverrideMinimumPrice;
            if (ImGui.Checkbox($"Use a different minimum price##floor_override_{rule.ItemId}_{rule.IsHq}", ref overrideFloor))
            {
                rule.OverrideMinimumPrice = overrideFloor;
                configuration.Save();
            }
            if (rule.OverrideMinimumPrice)
            {
                ImGui.SameLine();
                var floor = rule.MinimumPriceGil;
                ImGui.SetNextItemWidth(130f);
                if (ImGui.InputInt($"gil minimum##rule_floor_{rule.ItemId}_{rule.IsHq}", ref floor, 100, 1000))
                {
                    rule.MinimumPriceGil = Math.Clamp(floor, 1, 999_999_999);
                    configuration.Save();
                }
                ImGui.TextDisabled("The plugin will not lower this item below that price.");
            }

            ImGui.Spacing();
            var overrideMaxDrop = rule.OverrideMaxDrop;
            if (ImGui.Checkbox($"Use a different maximum price drop##maxdrop_override_{rule.ItemId}_{rule.IsHq}", ref overrideMaxDrop))
            {
                rule.OverrideMaxDrop = overrideMaxDrop;
                configuration.Save();
            }
            if (rule.OverrideMaxDrop)
            {
                ImGui.SameLine();
                var maxDrop = rule.MaxDropPercent;
                ImGui.SetNextItemWidth(90f);
                if (ImGui.InputInt($"% maximum##rule_maxdrop_{rule.ItemId}_{rule.IsHq}", ref maxDrop, 1, 5))
                {
                    rule.MaxDropPercent = Math.Clamp(maxDrop, 1, 99);
                    configuration.Save();
                }
                ImGui.TextDisabled("A larger one-run drop is skipped instead of being applied.");
            }

            ImGui.Spacing();
            var effective = configuration.ResolveItemPricing(rule.ItemId, rule.IsHq);
            ImGui.TextUnformatted("Effective behavior");
            ImGui.TextDisabled(BuildHumanItemRuleSummary(effective));

            if (ImGui.SmallButton($"Remove custom rule##remove_rule_{rule.ItemId}_{rule.IsHq}"))
                removeRule = rule;
            ImGui.Spacing();
        }

        if (removeRule is not null)
            configuration.RemoveItemRule(removeRule.ItemId, removeRule.IsHq);

        if (editingLocked)
        {
            ImGui.EndDisabled();
            ImGui.TextDisabled("Item rules are locked while a pricing operation is active.");
        }
    }

    private void DrawPricingAndMatchlistTab()
    {
        DrawPricingPanel();

        if (ImGui.CollapsingHeader(
                $"Protected sellers · {configuration.MatchlistedRetainerNames.Count}###protected_sellers"))
            DrawMatchlistPanel();

        if (ImGui.CollapsingHeader("Advanced diagnostics"))
            DrawDiagnosticsTab();

        var autoFit = configuration.AutoFitDashboard;
        if (ImGui.Checkbox("Automatically fit dashboard", ref autoFit))
        {
            configuration.AutoFitDashboard = autoFit;
            resizeStartSize = null;
            configuration.Save();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Resizing the dashboard manually turns auto-fit off.");
    }

    private void DrawPricingPanel()
    {
        var editingLocked = multiRunner.IsRunning || autoRunner.IsRunning || marketCheck.IsBusy;
        if (editingLocked)
            ImGui.BeginDisabled();

        if (ImGui.CollapsingHeader($"Pricing defaults · {BuildHumanPricingSummary()}###pricing_defaults", ImGuiTreeNodeFlags.DefaultOpen))
        {
            ImGui.TextUnformatted("Undercut style");
            ImGui.TextWrapped("Fixed gil subtracts a set amount. Percentage uses the competitor's price.");
            if (ImGui.Button("Fixed gil##pricing_fixed"))
            {
                configuration.PricingMode = UndercutPricingMode.FixedAmount;
                configuration.Save();
            }
            ImGui.SameLine();
            if (ImGui.Button("Percentage##pricing_percent"))
            {
                configuration.PricingMode = UndercutPricingMode.Percentage;
                configuration.Save();
            }

            ImGui.Spacing();
            if (configuration.PricingMode == UndercutPricingMode.FixedAmount)
            {
                ImGui.TextUnformatted("How many gil below the competitor?");
                var amount = configuration.FixedUndercutAmount;
                ImGui.SetNextItemWidth(150f);
                if (ImGui.InputInt("gil##global_undercut", ref amount, 1, 10))
                {
                    configuration.FixedUndercutAmount = Math.Clamp(amount, 1, 999_999_999);
                    configuration.Save();
                }
                var example = Math.Max(1, 20_000 - configuration.FixedUndercutAmount);
                ImGui.TextDisabled($"Example: competitor 20,000 -> your target {example:N0} gil.");
            }
            else
            {
                ImGui.TextUnformatted("How many percent below the competitor?");
                var percent = configuration.PercentageUndercut;
                ImGui.SetNextItemWidth(120f);
                if (ImGui.InputInt("%##global_percent", ref percent, 1, 5))
                {
                    configuration.PercentageUndercut = Math.Clamp(percent, 1, 99);
                    configuration.Save();
                }
                var example = 20_000 * (100 - configuration.PercentageUndercut) / 100;
                ImGui.TextDisabled($"Example: competitor 20,000 -> your target {example:N0} gil.");
            }
        }

        ImGui.Spacing();
        if (ImGui.CollapsingHeader("Safety limits", ImGuiTreeNodeFlags.DefaultOpen))
        {
            var floorEnabled = configuration.MinimumPriceEnabled;
            if (ImGui.Checkbox("Never go below a minimum price##global_floor", ref floorEnabled))
            {
                configuration.MinimumPriceEnabled = floorEnabled;
                configuration.Save();
            }
            if (configuration.MinimumPriceEnabled)
            {
                ImGui.SameLine();
                var floor = configuration.MinimumPriceGil;
                ImGui.SetNextItemWidth(150f);
                if (ImGui.InputInt("gil minimum##global_floor_value", ref floor, 100, 1000))
                {
                    configuration.MinimumPriceGil = Math.Clamp(floor, 1, 999_999_999);
                    configuration.Save();
                }
            }
            ImGui.TextWrapped(configuration.MinimumPriceEnabled
                ? $"A suggested price below {configuration.MinimumPriceGil:N0} is stopped at the minimum instead. This never raises an already-lower listing."
                : "Off: normal pricing may go as low as the market requires.");

            ImGui.Spacing();
            var maxDropEnabled = configuration.MaxDropProtectionEnabled;
            if (ImGui.Checkbox("Block very large price drops##global_max_drop", ref maxDropEnabled))
            {
                configuration.MaxDropProtectionEnabled = maxDropEnabled;
                configuration.Save();
            }
            if (configuration.MaxDropProtectionEnabled)
            {
                ImGui.SameLine();
                var maxDrop = configuration.MaxDropPercent;
                ImGui.SetNextItemWidth(100f);
                if (ImGui.InputInt("% maximum drop##global_max_drop_value", ref maxDrop, 1, 5))
                {
                    configuration.MaxDropPercent = Math.Clamp(maxDrop, 1, 99);
                    configuration.Save();
                }
            }
            ImGui.TextWrapped(configuration.MaxDropProtectionEnabled
                ? $"If one run would lower your listing by more than {configuration.MaxDropPercent}%, the plugin leaves it unchanged."
                : "Off: there is no percentage limit on a downward change.");

            ImGui.Spacing();
            var outlierEnabled = configuration.OutlierProtectionEnabled;
            if (ImGui.Checkbox("Protect against suspiciously cheap listings##global_outlier", ref outlierEnabled))
            {
                configuration.OutlierProtectionEnabled = outlierEnabled;
                configuration.Save();
            }
            if (configuration.OutlierProtectionEnabled)
            {
                ImGui.SameLine();
                var gap = configuration.OutlierGapPercent;
                ImGui.SetNextItemWidth(100f);
                if (ImGui.InputInt("% gap##global_outlier_gap", ref gap, 5, 10))
                {
                    configuration.OutlierGapPercent = Math.Clamp(gap, 10, 95);
                    configuration.Save();
                }
            }
            ImGui.TextWrapped(configuration.OutlierProtectionEnabled
                ? $"If one seller is alone at the cheapest price and is {configuration.OutlierGapPercent}%+ below the next price tier, the plugin treats it as suspicious and does not chase it."
                : "Off: the cheapest eligible listing is trusted normally.");
        }

        ImGui.Spacing();
        if (ImGui.CollapsingHeader($"Price Recovery · {(configuration.PriceRecoveryEnabled ? "On" : "Off")}###price_recovery"))
        {
            var recoveryEnabled = configuration.PriceRecoveryEnabled;
            if (ImGui.Checkbox("Raise my price when I am safely the cheapest##global_price_recovery", ref recoveryEnabled))
            {
                configuration.PriceRecoveryEnabled = recoveryEnabled;
                configuration.Save();
            }
            ImGui.TextWrapped("With your listing at 10,000 gil and the next seller at 15,000 gil, Recovery can raise your price toward 14,999 gil.");

            if (configuration.PriceRecoveryEnabled)
            {
                ImGui.Spacing();
                ImGui.TextUnformatted("How big must the gap be before raising?");
                var gapMode = configuration.RecoveryGapMode;
                if (ImGui.Button("At least X gil##recovery_gap_mode_gil"))
                {
                    configuration.RecoveryGapMode = PriceRecoveryGapMode.FixedGil;
                    configuration.Save();
                }
                ImGui.SameLine();
                if (ImGui.Button("At least X percent##recovery_gap_mode_percent"))
                {
                    configuration.RecoveryGapMode = PriceRecoveryGapMode.Percentage;
                    configuration.Save();
                }
                ImGui.SameLine();
                if (gapMode == PriceRecoveryGapMode.FixedGil)
                {
                    var recoveryGap = configuration.PriceRecoveryMinimumGapGil;
                    ImGui.SetNextItemWidth(130f);
                    if (ImGui.InputInt("gil gap##recovery_gap_gil", ref recoveryGap, 100, 1000))
                    {
                        configuration.PriceRecoveryMinimumGapGil = Math.Clamp(recoveryGap, 1, 999_999_999);
                        configuration.Save();
                    }
                    ImGui.TextWrapped($"Recovery only starts when the next seller is at least {configuration.PriceRecoveryMinimumGapGil:N0} gil higher than you.");
                }
                else
                {
                    var recoveryGapPercent = configuration.PriceRecoveryMinimumGapPercent;
                    ImGui.SetNextItemWidth(100f);
                    if (ImGui.InputInt("% gap##recovery_gap_percent", ref recoveryGapPercent, 1, 5))
                    {
                        configuration.PriceRecoveryMinimumGapPercent = Math.Clamp(recoveryGapPercent, 1, 99);
                        configuration.Save();
                    }
                    ImGui.TextWrapped($"Recovery only starts when the next seller is at least {configuration.PriceRecoveryMinimumGapPercent}% higher than you.");
                }

                ImGui.Spacing();
                var maxRaiseEnabled = configuration.PriceRecoveryMaxRaiseEnabled;
                if (ImGui.Checkbox("Limit how much one run may raise a price##global_recovery_max_raise", ref maxRaiseEnabled))
                {
                    configuration.PriceRecoveryMaxRaiseEnabled = maxRaiseEnabled;
                    configuration.Save();
                }
                if (configuration.PriceRecoveryMaxRaiseEnabled)
                {
                    ImGui.SameLine();
                    var maxRaise = configuration.PriceRecoveryMaxRaisePercent;
                    ImGui.SetNextItemWidth(100f);
                    if (ImGui.InputInt("% maximum raise##global_recovery_max_raise_value", ref maxRaise, 5, 10))
                    {
                        configuration.PriceRecoveryMaxRaisePercent = Math.Clamp(maxRaise, 1, 999);
                        configuration.Save();
                    }
                    ImGui.TextWrapped($"A recovery larger than {configuration.PriceRecoveryMaxRaisePercent}% in one run is blocked instead of applied.");
                }
                else
                {
                    ImGui.TextDisabled("Off: Price Recovery has no percentage cap on upward changes.");
                }
            }
        }

        if (editingLocked)
        {
            ImGui.EndDisabled();
            ImGui.TextDisabled("Pricing settings are locked while a pricing operation is active.");
        }
    }

    private void DrawMatchlistPanel()
    {
        ImGui.TextWrapped("If a protected seller is at the cheapest eligible price, RU matches that price.");
        ImGui.TextWrapped("Retainer names are matched exactly, ignoring case.");

        var editingLocked = multiRunner.IsRunning || autoRunner.IsRunning || marketCheck.IsBusy;
        if (editingLocked)
            ImGui.BeginDisabled();

        ImGui.SetNextItemWidth(280f);
        var pressedEnter = ImGui.InputText("Retainer name##matchlistInput", ref matchlistInput, 64, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();
        var addPressed = ImGui.Button("Protect this seller");
        if (pressedEnter || addPressed)
            TryAddMatchlistEntry();

        if (configuration.MatchlistedRetainerNames.Count == 0)
        {
            ImGui.TextDisabled("No protected sellers yet.");
        }
        else if (ImGui.BeginTable("##MatchlistTable", 2, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("Protected retainer", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Action", ImGuiTableColumnFlags.WidthFixed, 90);
            ImGui.TableHeadersRow();

            string? removeName = null;
            foreach (var name in configuration.MatchlistedRetainerNames)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn(); ImGui.TextUnformatted(name);
                ImGui.TableNextColumn();
                if (ImGui.SmallButton($"Remove##matchlist_{name}"))
                    removeName = name;
            }

            ImGui.EndTable();

            if (removeName is not null && configuration.RemoveMatchlistedRetainer(removeName))
                matchlistFeedback = $"Removed {removeName} from protected sellers.";
        }

        if (editingLocked)
        {
            ImGui.EndDisabled();
            ImGui.TextDisabled("Seller protection is locked while a pricing operation is active.");
        }

        if (!string.IsNullOrWhiteSpace(matchlistFeedback))
            ImGui.TextDisabled(matchlistFeedback);
    }

    private void TryAddMatchlistEntry()
    {
        var trimmed = matchlistInput.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            matchlistFeedback = "Enter a retainer name first.";
            return;
        }

        if (configuration.IsRetainerMatchlisted(trimmed))
        {
            matchlistFeedback = $"{trimmed} is already protected.";
            return;
        }

        if (configuration.AddMatchlistedRetainer(trimmed))
        {
            matchlistFeedback = $"Added {trimmed} to protected sellers.";
            matchlistInput = string.Empty;
        }
    }

    private void DrawDiagnosticsTab()
    {
        if (ImGui.CollapsingHeader("Current item pipeline"))
        {
            ImGui.TextDisabled("Detailed state for the currently processed listing.");
            DrawCurrentItemPanel();
        }

        if (ImGui.CollapsingHeader("Retainer scanner"))
        {
            ImGui.TextDisabled("Sell-list visibility, row mapping and market-container diagnostics.");
            DrawScannerDiagnostics();
        }

        if (ImGui.CollapsingHeader("Raw row / slot mapping"))
        {
            ImGui.TextDisabled("Raw UI row <-> RetainerMarket slot mapping used by the pricing engine.");
            DrawListingsTable();
        }
    }

    private void DrawCurrentItemPanel()
    {
        ImGui.TextUnformatted($"State: {marketCheck.StateLabel}");
        ImGui.TextWrapped(marketCheck.Status);

        if (marketCheck.DryRunMode)
            ImGui.TextDisabled("DRY RUN SAFETY ACTIVE - no Asking Price write and no Confirm.");

        if (marketCheck.SelectedListing is { } selected)
        {
            ImGui.TextUnformatted($"Selected: row {selected.UiRow + 1} / raw {selected.MarketSlot} | {selected.ItemName}{(selected.IsHq ? " HQ" : string.Empty)}");
            ImGui.TextUnformatted($"Original: {selected.UnitPrice:N0} gil");
        }

        if (marketCheck.SelectedListing.HasValue)
        {
            ImGui.TextUnformatted(marketCheck.ActiveItemRuleApplied
                ? $"Item rule: {marketCheck.ActiveItemRuleSummary}"
                : "Item rule: global defaults");
        }

        if (marketCheck.LowestCompetitorPrice is { } lowest)
            ImGui.TextUnformatted($"Lowest eligible: {lowest:N0}{(string.IsNullOrWhiteSpace(marketCheck.LowestCompetitorRetainerName) ? string.Empty : $" | {marketCheck.LowestCompetitorRetainerName}")}");
        if (marketCheck.ProposedPrice is { } proposed)
            ImGui.TextUnformatted($"Target: {proposed:N0} | {marketCheck.PricingActionLabel}");
        if (marketCheck.UsedMatchlistRule)
            ImGui.TextUnformatted($"Matchlist protected: {marketCheck.MatchlistedRetainerName}");
        if (marketCheck.UsedMinimumPriceFloor)
            ImGui.TextUnformatted($"Minimum-price floor applied: {marketCheck.ActiveMinimumPriceGil:N0}");
        if (marketCheck.CalculatedDropPercent is { } dropPercent)
            ImGui.TextUnformatted($"One-run drop: {dropPercent:F1}% | limit {marketCheck.ActiveMaxDropPercent}%{(marketCheck.MaxDropProtectionBlocked ? " | BLOCKED" : string.Empty)}");
        if (marketCheck.OutlierNextTierPrice is { } nextTier)
            ImGui.TextUnformatted($"Outlier guard: cheapest tier -> next tier {nextTier:N0} | gap {(marketCheck.OutlierGapPercentObserved ?? 0):F1}%{(marketCheck.SuspiciousOutlierBlocked ? " | BLOCKED" : string.Empty)}");
        if (marketCheck.PriceRecoveryCompetitorPrice is { } recoveryCompetitor)
            ImGui.TextUnformatted($"Price Recovery: current -> next competitor {recoveryCompetitor:N0} | gap {(marketCheck.PriceRecoveryGapGil ?? 0):N0} gil / {(marketCheck.PriceRecoveryGapPercentObserved ?? 0):F1}%{(marketCheck.UsedPriceRecovery ? " | ACTIVE" : marketCheck.PriceRecoverySafetyBlocked ? " | BLOCKED" : string.Empty)}");
        if (marketCheck.CalculatedRaisePercent is { } raisePercent)
            ImGui.TextUnformatted($"One-run raise: {raisePercent:F1}% | limit {(configuration.PriceRecoveryMaxRaiseEnabled ? $"{configuration.PriceRecoveryMaxRaisePercent}%" : "off")}");
        if (marketCheck.PriceRecoveryOwnListingBlockPrice is { } ownBlock)
            ImGui.TextUnformatted($"Price Recovery own-retainer guard: blocked by your own listing at {ownBlock:N0}");
        if (marketCheck.ObservedPriceFieldValue is { } observed)
            ImGui.TextUnformatted($"Asking Price field: {observed:N0}");
        if (marketCheck.PostConfirmObservedPrice is { } liveObserved)
            ImGui.TextUnformatted($"Post-confirm raw price: {liveObserved:N0}");
        if (marketCheck.ListingsObserved > 0 || marketCheck.OfferingsPacketsObserved > 0)
        {
            ImGui.TextUnformatted($"Market data: {marketCheck.OfferingsPacketsObserved} packet(s) | {marketCheck.ListingsObserved} listing(s) observed | {marketCheck.EligibleListingsObserved} eligible");
            ImGui.TextUnformatted($"Quality split: {marketCheck.NqListingsObserved} NQ | {marketCheck.HqListingsObserved} HQ | native cross-check {(marketCheck.NativeQualityValidationAvailable ? $"{marketCheck.NativeQualityRowsMatched} matched / {marketCheck.NativeQualityCorrections} quality corrected / {marketCheck.NativeStaleRowsIgnored} stale native row(s) ignored" : "unavailable")}");
            if (marketCheck.ExpectedMarketRequestId >= 0 || marketCheck.IgnoredStaleOfferingsPackets > 0)
                ImGui.TextUnformatted($"Request sync: active {marketCheck.ExpectedMarketRequestId} | stale packet(s) ignored {marketCheck.IgnoredStaleOfferingsPackets}");
        }
        if (marketCheck.ExpectedRetainerId != 0)
            ImGui.TextUnformatted($"Expected retainer ID: {marketCheck.ExpectedRetainerId:X} | scanner active: {scanner.ActiveRetainerId:X}");
        if (marketCheck.UsedCachedQuote)
            ImGui.TextUnformatted("Quote: CACHE HIT");
        if (marketCheck.ThrottleBackoffs > 0)
            ImGui.TextUnformatted($"MB throttle backoffs: {marketCheck.ThrottleBackoffs}");
        if (!string.IsNullOrWhiteSpace(marketCheck.LastError))
            ImGui.TextWrapped($"Last error: {marketCheck.LastError}");
    }

    private void DrawScannerDiagnostics()
    {
        ImGui.TextUnformatted($"Scanner: {scanner.Status}");
        ImGui.TextUnformatted($"Retainer: {scanner.ActiveRetainerName}");
        ImGui.TextUnformatted($"Sell list: {(scanner.SellListVisible ? "VISIBLE" : "not visible")} | Market container: {(scanner.MarketContainerLoaded ? "LOADED" : "waiting")}");
        ImGui.TextUnformatted($"Listings: {scanner.Listings.Count} | row mapping {scanner.MappedListings}/{scanner.Listings.Count} {(scanner.UiOrderMappingReady ? "READY" : "incomplete")}");

        if (scanner.LastSuccessfulScanUtc is { } lastScan)
            ImGui.TextUnformatted($"Last scan: {lastScan.ToLocalTime():HH:mm:ss.fff}");

        if (ImGui.Button("Force scanner refresh"))
            scanner.ForceRefresh();
    }

    private void DrawListingsTable()
    {
        if (scanner.Listings.Count == 0)
        {
            ImGui.TextDisabled("No active listings are currently readable.");
            return;
        }

        if (!ImGui.BeginTable(
                "##RetainerListings",
                8,
                ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable,
                new Vector2(0, 360)))
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Row", ImGuiTableColumnFlags.WidthFixed, 45);
        ImGui.TableSetupColumn("Raw", ImGuiTableColumnFlags.WidthFixed, 55);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Item ID", ImGuiTableColumnFlags.WidthFixed, 75);
        ImGui.TableSetupColumn("Qty", ImGuiTableColumnFlags.WidthFixed, 50);
        ImGui.TableSetupColumn("HQ", ImGuiTableColumnFlags.WidthFixed, 38);
        ImGui.TableSetupColumn("Unit", ImGuiTableColumnFlags.WidthFixed, 100);
        ImGui.TableSetupColumn("Total", ImGuiTableColumnFlags.WidthFixed, 105);
        ImGui.TableHeadersRow();

        foreach (var listing in scanner.Listings)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn(); ImGui.TextUnformatted(listing.UiRowLabel);
            ImGui.TableNextColumn(); ImGui.TextUnformatted(listing.MarketSlot.ToString());
            ImGui.TableNextColumn(); ImGui.TextUnformatted(listing.ItemName);
            ImGui.TableNextColumn(); ImGui.TextUnformatted(listing.ItemId.ToString());
            ImGui.TableNextColumn(); ImGui.TextUnformatted(listing.Quantity.ToString("N0"));
            ImGui.TableNextColumn(); ImGui.TextUnformatted(listing.IsHq ? "Yes" : "No");
            ImGui.TableNextColumn(); ImGui.TextUnformatted($"{listing.UnitPrice:N0}");
            ImGui.TableNextColumn(); ImGui.TextUnformatted($"{listing.TotalPrice:N0}");
        }

        ImGui.EndTable();
    }

    private bool PreferMultiRunAsLatest()
    {
        if (multiRunner.IsRunning)
            return true;
        if (autoRunner.IsRunning)
            return false;

        if (multiRunner.LastRunFinishedUtc is { } multiFinished && autoRunner.LastRunFinishedUtc is { } autoFinished)
            return multiFinished >= autoFinished;
        if (multiRunner.LastRunFinishedUtc.HasValue)
            return true;
        if (autoRunner.LastRunFinishedUtc.HasValue)
            return false;

        return multiRunner.TotalRetainers > 0 || multiRunner.Summaries.Count > 0;
    }

    private string BuildHumanPricingSummary()
    {
        return configuration.PricingMode == UndercutPricingMode.FixedAmount
            ? $"Undercut by {configuration.FixedUndercutAmount:N0} gil"
            : $"Undercut by {configuration.PercentageUndercut}%";
    }

    private static string BuildHumanItemRuleSummary(ResolvedItemPricingSettings settings)
    {
        if (settings.Ignore)
            return "Do not touch this item.";

        var pricing = settings.PricingMode == UndercutPricingMode.FixedAmount
            ? $"undercut by {settings.FixedUndercutAmount:N0} gil"
            : $"undercut by {settings.PercentageUndercut}%";
        var floor = settings.MinimumPriceEnabled ? $"minimum {settings.MinimumPriceGil:N0} gil" : "no minimum price";
        var drop = settings.MaxDropProtectionEnabled ? $"maximum {settings.MaxDropPercent}% one-run drop" : "no one-run drop limit";
        return $"{pricing} | {floor} | {drop}";
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalHours >= 1)
            return $"{(int)duration.TotalHours}h {duration.Minutes}m {duration.Seconds}s";
        if (duration.TotalMinutes >= 1)
            return $"{(int)duration.TotalMinutes}m {duration.Seconds}s";
        return $"{duration.TotalSeconds:F1}s";
    }
}

