using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Component.GUI;
using RetainerUndercut.Services;

namespace RetainerUndercut.Windows;

/// <summary>
/// Compact run controls attached to the native retainer windows.
/// - RetainerSellList and its Adjust Price dialog: current-retainer controls.
/// - RetainerList: all-enabled-retainer controls.
///
/// This remains an ImGui companion rather than a native-node injection so a game UI update cannot
/// leave persistent custom nodes behind or break the retainer addon layout.
/// </summary>
internal sealed class RetainerQuickRunOverlay
{
    private const float WindowWidth = 300f;

    private readonly IGameGui gameGui;
    private readonly RetainerListingScanner scanner;
    private readonly SingleListingMarketCheck marketCheck;
    private readonly AutoRetainerUndercutRunner autoRunner;
    private readonly MultiRetainerUndercutRunner multiRunner;
    private readonly IPluginLog log;
    private bool drawFailureLogged;
    private bool retainerListWasVisible;

    private enum QuickRunSurface
    {
        CurrentRetainer,
        AllRetainers,
    }

    public RetainerQuickRunOverlay(
        IGameGui gameGui,
        RetainerListingScanner scanner,
        SingleListingMarketCheck marketCheck,
        AutoRetainerUndercutRunner autoRunner,
        MultiRetainerUndercutRunner multiRunner,
        IPluginLog log)
    {
        this.gameGui = gameGui;
        this.scanner = scanner;
        this.marketCheck = marketCheck;
        this.autoRunner = autoRunner;
        this.multiRunner = multiRunner;
        this.log = log;
    }

    public void Draw()
    {
        try
        {
            DrawInternal();
        }
        catch (Exception ex)
        {
            // Keep an overlay failure from affecting the repricing engine itself, without spamming the log every frame.
            if (!drawFailureLogged)
            {
                drawFailureLogged = true;
                log.Error(ex, "Retainer Undercut quick-run overlay draw failed.");
            }
        }
    }

    private unsafe void DrawInternal()
    {
        // Prefer the sell list if a transition briefly leaves both main retainer addons visible.
        var sellListRef = gameGui.GetAddonByName("RetainerSellList");
        if (!sellListRef.IsNull && sellListRef.IsVisible)
        {
            retainerListWasVisible = false;

            // When the native Adjust Price dialog is open, attach our companion
            // bar to that dialog instead of leaving it attached to the market list.
            //
            // This keeps the controls visually associated with the window the
            // user is currently interacting with and prevents the bar from
            // sitting across the Adjust Price dialog on smaller resolutions.
            var adjustPriceRef = gameGui.GetAddonByName("RetainerSell");

            if (!adjustPriceRef.IsNull && adjustPriceRef.IsVisible)
            {
                DrawForAddon(
                    (AtkUnitBase*)adjustPriceRef.Address,
                    QuickRunSurface.CurrentRetainer);
            }
            else
            {
                DrawForAddon(
                    (AtkUnitBase*)sellListRef.Address,
                    QuickRunSurface.CurrentRetainer);
            }

            return;
        }

        var retainerListRef = gameGui.GetAddonByName("RetainerList");
        if (!retainerListRef.IsNull && retainerListRef.IsVisible)
        {
            if (!retainerListWasVisible &&
                !multiRunner.IsRunning &&
                !autoRunner.IsRunning)
            {
                multiRunner.RefreshRetainers();
            }

            retainerListWasVisible = true;

            DrawForAddon(
                (AtkUnitBase*)retainerListRef.Address,
                QuickRunSurface.AllRetainers);

            return;
        }

        retainerListWasVisible = false;
    }

    private unsafe void DrawForAddon(AtkUnitBase* addon, QuickRunSurface surface)
    {
        if (addon is null)
            return;

        var addonWidth = addon->GetScaledWidth(true);
        var addonHeight = addon->GetScaledHeight(true);
        if (addonWidth <= 0f || addonHeight <= 0f)
            return;

        var position = ResolvePosition(addon, addonWidth, addonHeight);
        ImGui.SetNextWindowPos(position, ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(WindowWidth, 0f), ImGuiCond.Always);

        const ImGuiWindowFlags flags =
            ImGuiWindowFlags.NoTitleBar |
            ImGuiWindowFlags.NoResize |
            ImGuiWindowFlags.NoMove |
            ImGuiWindowFlags.NoCollapse |
            ImGuiWindowFlags.NoScrollbar |
            ImGuiWindowFlags.NoScrollWithMouse |
            ImGuiWindowFlags.NoSavedSettings |
            ImGuiWindowFlags.AlwaysAutoResize |
            ImGuiWindowFlags.NoFocusOnAppearing;

        var open = true;
        var visible = ImGui.Begin("##RetainerUndercutQuickRun", ref open, flags);
        try
        {
            if (visible)
                DrawContents(surface);
        }
        finally
        {
            ImGui.End();
        }
    }

    private static unsafe Vector2 ResolvePosition(AtkUnitBase* addon, float addonWidth, float addonHeight)
    {
        _ = addonWidth;

        // FFXIV addon bounds include a little invisible/shadow padding below and to the left of
        // the visible frame. Placing at +2 therefore still looks detached. Match the proven
        // bottom-attachment offsets used by Allagan's generic overlay helper: inset 10 px from
        // the addon's X and overlap the reported bottom edge by 10 px. Visually this lands the
        // companion bar directly against the native window without covering its usable content.
        return new Vector2(
            addon->X + 10f,
            addon->Y + addonHeight - 10f);
    }

    private void DrawContents(QuickRunSurface surface)
    {
        var controlScope = multiRunner.IsRunning
            ? QuickRunSurface.AllRetainers
            : autoRunner.IsRunning ? QuickRunSurface.CurrentRetainer : surface;

        // Keep a press in one scope from completing on the other after an addon transition.
        ImGui.PushID((int)controlScope);
        try
        {
            DrawHeading(controlScope);
            if (multiRunner.IsRunning)
            {
                if (DrawStopAndProgress(
                        multiRunner.DryRunMode,
                        $"{multiRunner.CurrentRetainerNumber}/{multiRunner.TotalRetainers} · {multiRunner.CurrentRetainerName}"))
                    multiRunner.RequestStop();
                return;
            }

            if (autoRunner.IsRunning)
            {
                if (DrawStopAndProgress(
                        autoRunner.DryRunMode,
                        $"{autoRunner.CurrentNumber}/{autoRunner.TotalItems} · {autoRunner.RetainerName}"))
                    autoRunner.RequestStop();
                return;
            }

            if (controlScope == QuickRunSurface.AllRetainers)
                DrawAllRetainerControls();
            else
                DrawCurrentRetainerControls();
        }
        finally
        {
            ImGui.PopID();
        }
    }

    private static void DrawHeading(QuickRunSurface surface)
    {
        ImGui.TextWrapped(surface == QuickRunSurface.AllRetainers
            ? "Retainer Undercut · All retainers"
            : "Retainer Undercut · Current retainer");
    }

    private void DrawCurrentRetainerControls()
    {
        var canStart = CanStartCurrentRetainer();
        var (preview, apply) = RunActionButtons.Draw(canStart, fillWidth: true);
        if (preview)
            autoRunner.Start(dryRun: true);
        else if (apply)
            autoRunner.Start(dryRun: false);

        DrawStatus(canStart
            ? $"{scanner.ActiveRetainerName} · {scanner.Listings.Count} listings"
            : CurrentBlockReason());
    }

    private void DrawAllRetainerControls()
    {
        var canStart = multiRunner.CanStartAll;
        var (preview, apply) = RunActionButtons.Draw(canStart, fillWidth: true);
        if (preview)
            multiRunner.Start(dryRun: true);
        else if (apply)
            multiRunner.Start(dryRun: false);

        DrawStatus(canStart
            ? $"{multiRunner.EnabledRetainerCount} enabled · {multiRunner.EnabledListingCount} listings"
            : multiRunner.StartBlockReason);
    }

    private bool CanStartCurrentRetainer() =>
        !multiRunner.IsRunning &&
        !autoRunner.IsRunning &&
        !marketCheck.IsBusy &&
        scanner.SellListVisible &&
        scanner.MarketContainerLoaded &&
        scanner.UiOrderMappingReady &&
        scanner.Listings.Count > 0;

    private string CurrentBlockReason()
    {
        if (marketCheck.IsBusy)
            return "Waiting for the current market check to finish.";
        if (!scanner.MarketContainerLoaded)
            return "Waiting for retainer market data.";
        if (scanner.Listings.Count == 0)
            return "No active market listings detected.";
        if (!scanner.UiOrderMappingReady)
            return "Waiting for the sell-list rows to finish loading.";
        return "Current retainer is not ready yet.";
    }

    private static bool DrawStopAndProgress(bool dryRun, string progress)
    {
        var label = dryRun ? "Stop Preview" : "EMERGENCY STOP";
        var style = ImGui.GetStyle();
        var inline = ImGui.CalcTextSize(label).X + 2f * style.FramePadding.X +
            style.ItemSpacing.X + ImGui.CalcTextSize(progress).X <= ImGui.GetContentRegionAvail().X;

        var stop = ImGui.Button(label);
        if (inline)
            ImGui.SameLine();

        DrawStatus(progress);
        return stop;
    }

    private static void DrawStatus(string text)
    {
        ImGui.PushTextWrapPos(0f);
        try
        {
            ImGui.TextDisabled(text);
        }
        finally
        {
            ImGui.PopTextWrapPos();
        }
    }
}
