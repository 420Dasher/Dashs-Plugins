// <copyright file="MarketQuery.cs" company="Florian Maunier">
// Copyright (c) Florian Maunier. All rights reserved.
// </copyright>

namespace MarketBoardPlugin.Models
{
  internal readonly record struct MarketQuery(MarketScope Scope, string Target, uint ItemId, int Listings, int History)
  {
    internal static string? ResolveTarget(MarketScope scope, string? currentWorld) => scope switch
    {
      MarketScope.Europe => "Europe",
      MarketScope.America => "North-America",
      _ => currentWorld,
    };

    internal static string GetLabel(MarketScope scope) => scope switch
    {
      MarketScope.Europe => "Europe",
      MarketScope.America => "America",
      _ => "Current World",
    };
  }
}
