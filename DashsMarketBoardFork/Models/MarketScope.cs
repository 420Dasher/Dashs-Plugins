// <copyright file="MarketScope.cs" company="Florian Maunier">
// Copyright (c) Florian Maunier. All rights reserved.
// </copyright>

namespace MarketBoardPlugin.Models
{
  /// <summary>The market target preference.</summary>
  public enum MarketScope
  {
    /// <summary>The character's current world.</summary>
    CurrentWorld = 0,

    /// <summary>All European worlds.</summary>
    Europe = 1,

    /// <summary>All supported North American worlds.</summary>
    America = 2,
  }
}
