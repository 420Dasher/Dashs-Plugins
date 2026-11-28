// <copyright file="MarketBoardConfigWindow.cs" company="Florian Maunier">
// Copyright (c) Florian Maunier. All rights reserved.
// </copyright>

namespace MarketBoardPlugin
{
  using System;
  using System.Numerics;
  using Dalamud.Bindings.ImGui;
  using Dalamud.Interface.Windowing;
  using MarketBoardPlugin.Helpers;

  /// <summary>
  /// The market board config window.
  /// </summary>
  public class MarketBoardConfigWindow : Window
  {
    /// <summary>
    /// Initializes a new instance of the <see cref="MarketBoardConfigWindow"/> class.
    /// </summary>
    /// <param name="plugin">The <see cref="MBPlugin"/>.</param>
    public MarketBoardConfigWindow(MBPlugin plugin)
      : base("Dash's Market Board - Settings###DashsMarketBoardFork Settings")
    {
      this.Flags = ImGuiWindowFlags.AlwaysAutoResize;
      this.SizeConstraints = new WindowSizeConstraints
      {
        MinimumSize = new Vector2(380, 0),
        MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
      };

      this.Plugin = plugin ?? throw new ArgumentNullException(nameof(plugin));
    }

    private MBPlugin Plugin { get; init; }

    /// <inheritdoc/>
    public override void Draw()
    {
      ImGui.TextDisabled("DISPLAY & INTERACTION");
      ImGui.Separator();

      this.Checkbox("Context menu integration", "Toggles whether context menu integration is enabled", this.Plugin.Config.ContextMenuIntegration, (v) => this.Plugin.Config.ContextMenuIntegration = v);

      this.Checkbox("Show gil icon", "Toggles whether the Gil icon is shown", this.Plugin.Config.PriceIconShown, (v) => this.Plugin.Config.PriceIconShown = v);

      this.Checkbox("Exclude tax from totals", "Exclude sales tax from listing totals. Unit prices are always tax-exclusive.", this.Plugin.Config.NoGilSalesTax, (v) =>
      {
        this.Plugin.Config.NoGilSalesTax = v;
      });

      this.Checkbox("Hide recent sales", "Toggles whether the recent history is disabled", this.Plugin.Config.RecentHistoryDisabled, (v) => this.Plugin.Config.RecentHistoryDisabled = v);

      this.Checkbox("Automatically search hovered items", "Automatically select the item hovered in any of the in-game inventory window after 1 second.", this.Plugin.Config.WatchForHovered, (v) => this.Plugin.Config.WatchForHovered = v);

      ImGui.Spacing();
      ImGui.Separator();
      ImGui.TextDisabled("MARKET SCOPE");

      this.Checkbox("Include Oceania DC", "Toggles whether the Oceania DC should be included in the Cross-DC filter", this.Plugin.Config.IncludeOceaniaDC, (v) =>
      {
        this.Plugin.Config.IncludeOceaniaDC = v;
        this.Plugin.ResetMarketData();
      });

      ImGui.Separator();
      ImGui.TextDisabled("DATA FRESHNESS");
      ImGui.TextDisabled("Age of the last world-specific market upload.");

      var warning = Math.Clamp(
          this.Plugin.Config.FreshnessWarningMinutes, 1, 1439);

      var outdated = Math.Clamp(
          this.Plugin.Config.FreshnessOutdatedMinutes, warning + 1, 1440);

      ImGui.SetNextItemWidth(120);
      var changed = ImGui.InputInt("Warning age (minutes)", ref warning);
      warning = Math.Clamp(warning, 1, 1439);

      ImGui.SetNextItemWidth(120);
      changed |= ImGui.InputInt("Outdated age (minutes)", ref outdated);
      outdated = Math.Clamp(outdated, warning + 1, 1440);

      if (changed)
      {
        this.Plugin.Config.FreshnessWarningMinutes = warning;
        this.Plugin.Config.FreshnessOutdatedMinutes = outdated;
        this.Plugin.PluginInterface.SavePluginConfig(this.Plugin.Config);
      }

      ImGui.Separator();
      ImGui.TextDisabled("DATA RETRIEVAL");

      var itemRefreshTimeout = this.Plugin.Config.ItemRefreshTimeout;
      ImGui.SetNextItemWidth(120);
      ImGui.InputInt("Cache duration (ms)###refreshTimeout", ref itemRefreshTimeout);
      itemRefreshTimeout = Math.Max(0, itemRefreshTimeout);
      if (this.Plugin.Config.ItemRefreshTimeout != itemRefreshTimeout)
      {
        this.Plugin.Config.ItemRefreshTimeout = itemRefreshTimeout;
        this.Plugin.PluginInterface.SavePluginConfig(this.Plugin.Config);
      }

      var listingCount = this.Plugin.Config.ListingCount;
      ImGui.SetNextItemWidth(120);
      ImGui.InputInt("Listing count###listingCount", ref listingCount);
      listingCount = Math.Max(1, listingCount);
      if (this.Plugin.Config.ListingCount != listingCount)
      {
        this.Plugin.Config.ListingCount = listingCount;
        this.Plugin.PluginInterface.SavePluginConfig(this.Plugin.Config);
      }

      var historyCount = this.Plugin.Config.HistoryCount;
      ImGui.SetNextItemWidth(120);
      ImGui.InputInt("Sales history count###historyCount", ref historyCount);
      historyCount = Math.Max(0, historyCount);
      if (this.Plugin.Config.HistoryCount != historyCount)
      {
        this.Plugin.Config.HistoryCount = historyCount;
        this.Plugin.PluginInterface.SavePluginConfig(this.Plugin.Config);
      }
    }

    private void Checkbox(string label, string description, bool oldValue, Action<bool> setter)
    {
      if (Utilities.Checkbox(label, description, oldValue, setter))
      {
        this.Plugin.PluginInterface.SavePluginConfig(this.Plugin.Config);
      }
    }
  }
}
