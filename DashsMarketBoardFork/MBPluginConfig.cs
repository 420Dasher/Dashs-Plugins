// <copyright file="MBPluginConfig.cs" company="Florian Maunier">
// Copyright (c) Florian Maunier. All rights reserved.
// </copyright>

namespace MarketBoardPlugin
{
  using System;
  using System.Collections.Generic;
  using System.Diagnostics.CodeAnalysis;
  using Dalamud.Configuration;
  using MarketBoardPlugin.Models;

  /// <summary>
  /// Configuration for MBPlugin.
  /// </summary>
  public class MBPluginConfig : IPluginConfiguration
  {
    /// <summary>
    /// Gets or sets the version of the config file.
    /// </summary>
    public int Version { get; set; } = 1;

    /// <summary>
    /// Gets or sets the market scope preference.
    /// </summary>
    public MarketScope Scope { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the legacy cross data center mode was selected.
    /// </summary>
    public bool CrossDataCenter { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the legacy cross world mode was selected.
    /// </summary>
    public bool CrossWorld { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether 'Watch for hovered item' is enabled.
    /// </summary>
    public bool WatchForHovered { get; set; } = true;

    /// <summary>
    /// Gets the list of previously viewed items.
    /// </summary>
    [SuppressMessage("Design", "CA1002:Do not expose generic lists", Justification = "RemoveAll and RemoveRange required")]
    public List<uint> History { get; } = new List<uint>();

    /// <summary>
    /// Gets or sets a value indicating whether the 'Search with Market Board Plugin' is added to game context menus.
    /// </summary>
    public bool ContextMenuIntegration { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether 'PriceIconShown' is enabled.
    /// </summary>
    public bool PriceIconShown { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether 'NoGilSalesTax' is enabled.
    /// </summary>
    public bool NoGilSalesTax { get; set; }

    /// <summary>
    /// Gets or sets the market data warning age in minutes.
    /// </summary>
    public int FreshnessWarningMinutes { get; set; } = 5;

    /// <summary>
    /// Gets or sets the outdated market data age in minutes.
    /// </summary>
    public int FreshnessOutdatedMinutes { get; set; } = 30;

    /// <summary>
    ///  Gets or sets a value indicating the number of ms an item can be cached.
    /// </summary>
    public int ItemRefreshTimeout { get; set; } = 30000;

    /// <summary>
    ///  Gets or sets a value indicating whether the recent history menu is disabled or not.
    /// </summary>
    public bool RecentHistoryDisabled { get; set; }

    /// <summary>
    /// Gets the favorite items.
    /// </summary>
    public ICollection<uint> Favorites { get; } = new List<uint>();

    /// <summary>
    /// Gets or sets the number of listings to retrieve.
    /// </summary>
    public int ListingCount { get; set; } = 50;

    /// <summary>
    /// Gets or sets the number of historical entries to retrieve.
    /// </summary>
    public int HistoryCount { get; set; } = 50;

    /// <summary>
    /// Gets or sets a value indicating whether the legacy Oceania option was enabled.
    /// </summary>
    public bool IncludeOceaniaDC { get; set; } = true;

    internal bool MigrateScope()
    {
      if (this.Version < 2)
      {
        this.Scope = this.CrossDataCenter || this.CrossWorld ? MarketScope.Europe : MarketScope.CurrentWorld;
        this.Version = 2;
        return true;
      }

      if (Enum.IsDefined(this.Scope))
      {
        return false;
      }

      this.Scope = MarketScope.CurrentWorld;
      return true;
    }
  }
}
