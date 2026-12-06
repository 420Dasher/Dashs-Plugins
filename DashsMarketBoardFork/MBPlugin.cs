// <copyright file="MBPlugin.cs" company="Florian Maunier">
// Copyright (c) Florian Maunier. All rights reserved.
// </copyright>

namespace MarketBoardPlugin
{
  using System;
  using System.Collections.Generic;
  using System.Diagnostics.CodeAnalysis;
  using System.Globalization;
  using Dalamud.Bindings.ImGui;
  using Dalamud.Game.Command;
  using Dalamud.Game.Gui.ContextMenu;
  using Dalamud.Game.Text;
  using Dalamud.Game.Text.SeStringHandling.Payloads;
  using Dalamud.Interface.Windowing;
  using Dalamud.Plugin;
  using Dalamud.Plugin.Services;
  using Dalamud.Utility;
  using FFXIVClientStructs.FFXIV.Client.UI.Agent;
  using Lumina.Excel.Sheets;

  using MarketBoardPlugin.GUI;
  using MarketBoardPlugin.Helpers;
  using MarketBoardPlugin.Models.ShoppingList;

  /// <summary>
  /// The entry point of the plugin.
  /// </summary>
  [SuppressMessage("ReSharper", "UnusedMember.Global", Justification = "Plugin entry point")]
  public class MBPlugin : IDalamudPlugin
  {
    // API 15's AgentGrandCompanySupply does not expose the selected context item as a field.
    private const int GrandCompanySupplyContextItemOffset = 0x54;
    private const string ContextMenuSearchLabel = "Search in DMBF";

    private readonly MarketBoardWindow marketBoardWindow;

    private readonly MarketBoardConfigWindow marketBoardConfigWindow;

    private readonly MarketBoardShoppingListWindow marketBoardShoppingListWindow;

    private readonly ChatTwoIntegration chatTwoIntegration;

    /// <summary>
    /// Gets the window system.
    /// </summary>
    private readonly WindowSystem windowSystem = new(typeof(MBPlugin).AssemblyQualifiedName);

    private bool isDisposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="MBPlugin"/> class.
    /// This is the plugin's entry point.
    /// </summary>
    /// <param name="pluginInterface">The Dalamud plugin interface.</param>
    /// <param name="dataManager">The data manager.</param>
    /// <param name="commandManager">The command manager.</param>
    /// <param name="framework">The framework.</param>
    /// <param name="playerState">The player state.</param>
    /// <param name="clientState">The client session state.</param>
    /// <param name="gameGui">The game GUI.</param>
    /// <param name="textureProvider">The texture provider.</param>
    /// <param name="log">The plugin log.</param>
    /// <param name="contextMenu">The context menu.</param>
    public MBPlugin(
      IDalamudPluginInterface pluginInterface,
      IDataManager dataManager,
      ICommandManager commandManager,
      IFramework framework,
      IPlayerState playerState,
      IClientState clientState,
      IGameGui gameGui,
      ITextureProvider textureProvider,
      IPluginLog log,
      IContextMenu contextMenu)
    {
      ArgumentNullException.ThrowIfNull(pluginInterface);
      this.PluginInterface = pluginInterface;
      this.DataManager = dataManager;
      this.CommandManager = commandManager;
      this.Framework = framework;
      this.PlayerState = playerState;
      this.ClientState = clientState;
      this.GameGui = gameGui;
      this.TextureProvider = textureProvider;
      this.Log = log;
      this.ContextMenu = contextMenu;

      this.UniversalisClient = new UniversalisClient(this);

      this.Config = this.PluginInterface.GetPluginConfig() as MBPluginConfig ?? new MBPluginConfig();
      if (this.Config.MigrateScope())
      {
        this.PluginInterface.SavePluginConfig(this.Config);
      }

      this.marketBoardWindow = new MarketBoardWindow(this);
      this.marketBoardConfigWindow = new MarketBoardConfigWindow(this);
      this.marketBoardShoppingListWindow = new MarketBoardShoppingListWindow(this);

      this.windowSystem.AddWindow(this.marketBoardWindow);
      this.windowSystem.AddWindow(this.marketBoardConfigWindow);
      this.windowSystem.AddWindow(this.marketBoardShoppingListWindow);

      // Set up command handlers
      this.CommandManager.AddHandler("/dmbf", new CommandInfo(this.OnOpenMarketBoardCommand)
      {
        HelpMessage = "Open the market board window.",
      });

      this.PluginInterface.UiBuilder.Draw += this.DrawUi;
      this.PluginInterface.UiBuilder.OpenConfigUi += this.OpenConfigUi;
      this.PluginInterface.UiBuilder.OpenMainUi += this.OpenMainUi;

      // Set up context menu
      this.ContextMenu.OnMenuOpened += this.OnContextMenuOpened;
      this.chatTwoIntegration = new ChatTwoIntegration(pluginInterface, framework, log, this.DrawChatTwoItemSearch, this.Config.ContextMenuIntegration);

      // Set up number format
      this.NumberFormatInfo.CurrencySymbol = SeIconChar.Gil.ToIconString();
      this.NumberFormatInfo.CurrencyDecimalDigits = 0;

#if DEBUG
      this.marketBoardWindow.IsOpen = true;
#endif
    }

    /// <summary>
    /// Gets the plugin's name.
    /// </summary>
    public static string Name => "DashsMarketBoardFork";

    /// <summary>
    /// Gets the plugin's configuration.
    /// </summary>
    public MBPluginConfig Config { get; private set; }

    /// <summary>
    /// Gets the shopping list.
    /// </summary>
    public IList<SavedItem> ShoppingList { get; init; } = new List<SavedItem>();

    /// <summary>
    /// Gets the number format info.
    /// </summary>
    public NumberFormatInfo NumberFormatInfo { get; init; } = (NumberFormatInfo)CultureInfo.CurrentCulture.NumberFormat.Clone();

    /// <summary>
    /// Gets the Dalamud plugin interface.
    /// </summary>
    public IDalamudPluginInterface PluginInterface { get; init; }

    /// <summary>
    /// Gets the data manager.
    /// </summary>
    public IDataManager DataManager { get; init; }

    /// <summary>
    /// Gets the command manager.
    /// </summary>
    public ICommandManager CommandManager { get; init; }

    /// <summary>
    /// Gets the framework.
    /// </summary>
    public IFramework Framework { get; init; }

    /// <summary>
    /// Gets the player state.
    /// </summary>
    public IPlayerState PlayerState { get; init; }

    /// <summary>
    /// Gets the client session state.
    /// </summary>
    public IClientState ClientState { get; init; }

    /// <summary>
    /// Gets the game GUI.
    /// </summary>
    public IGameGui GameGui { get; init; }

    /// <summary>
    /// Gets the texture provider.
    /// </summary>
    public ITextureProvider TextureProvider { get; init; }

    /// <summary>
    /// Gets the plugin log.
    /// </summary>
    public IPluginLog Log { get; init; }

    /// <summary>
    /// Gets the context menu.
    /// </summary>
    public IContextMenu ContextMenu { get; init; }

    /// <summary>
    /// Gets the Universalis client used for accessing market board data.
    /// </summary>
    public UniversalisClient UniversalisClient { get; init; }

    /// <inheritdoc/>
    public void Dispose()
    {
      this.Dispose(true);
      GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Resets the market data.
    /// </summary>
    public void ResetMarketData()
    {
      this.marketBoardWindow.ResetMarketData();
    }

    /// <summary>
    /// Opens the main UI.
    /// </summary>
    public void OpenMainUi()
    {
      this.marketBoardWindow.IsOpen = true;
    }

    /// <summary>
    /// Opens the config UI.
    /// </summary>
    public void OpenConfigUi()
    {
      this.marketBoardConfigWindow.IsOpen = true;
    }

    internal void SetContextMenuIntegration(bool enabled)
    {
      this.Config.ContextMenuIntegration = enabled;
      this.chatTwoIntegration.SetEnabled(enabled);
    }

    /// <summary>
    /// Protected implementation of Dispose pattern.
    /// </summary>
    /// <param name="disposing">A value indicating whether we are disposing.</param>
    protected virtual void Dispose(bool disposing)
    {
      if (this.isDisposed)
      {
        return;
      }

      if (disposing)
      {
        this.chatTwoIntegration.Dispose();

        // Save config
        this.PluginInterface.SavePluginConfig(this.Config);

        // Unsubscribe UI events before disposing windows.
        this.PluginInterface.UiBuilder.Draw -= this.DrawUi;
        this.PluginInterface.UiBuilder.OpenConfigUi -= this.OpenConfigUi;
        this.PluginInterface.UiBuilder.OpenMainUi -= this.OpenMainUi;

        // Cancel market requests before disposing the HTTP client.
        this.windowSystem.RemoveAllWindows();
        this.marketBoardWindow.Dispose();
        this.UniversalisClient.Dispose();

        // Remove command handlers
        this.CommandManager.RemoveHandler("/dmbf");

        // Remove context menu handler
        this.ContextMenu.OnMenuOpened -= this.OnContextMenuOpened;
      }

      this.isDisposed = true;
    }

    private static uint NormalizeContextItemId(ulong rawItemId)
    {
      // Event item IDs and out-of-range values are not market items.
      return rawItemId is > 0 and < 2_000_000 ? ItemUtil.GetBaseId((uint)rawItemId).ItemId : 0u;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A managed lookup failure must not interrupt the game's context menu.")]
    private void OnContextMenuOpened(IMenuOpenedArgs args)
    {
      if (!this.Config.ContextMenuIntegration)
      {
        return;
      }

      try
      {
        var itemId = args.MenuType == ContextMenuType.Inventory
            ? (args.Target as MenuTargetInventory)?.TargetItem?.BaseItemId ?? 0u
            : NormalizeContextItemId(this.GetItemIdFromAgent(args.AddonName));

        if (itemId == 0u)
        {
          return;
        }

        var item = this.DataManager.Excel.GetSheet<Item>().GetRowOrDefault(itemId);
        if (!item.HasValue)
        {
          return;
        }

        args.AddMenuItem(new MenuItem
        {
          Name = ContextMenuSearchLabel,
          OnClicked = _ => this.OpenContextMenuItem(itemId),
          Prefix = SeIconChar.BoxedLetterM,
          PrefixColor = 48,
          IsEnabled = !item.Value.IsUntradable,
        });
      }
      catch (Exception ex)
      {
        this.Log.Warning(ex, "DMBF could not resolve the context-menu item.");
      }
    }

    private unsafe ulong GetItemIdFromAgent(string? addonName)
    {
      switch (addonName)
      {
        case "ChatLog":
          var chat = AgentChatLog.Instance();
          return chat != null ? chat->ContextItemId : 0u;
        case "GatheringNote":
          var gathering = AgentGatheringNote.Instance();
          return gathering != null ? gathering->ContextMenuItemId : 0u;
        case "GrandCompanySupplyList":
          var supply = AgentGrandCompanySupply.Instance();
          return supply != null ? *(uint*)((byte*)supply + GrandCompanySupplyContextItemOffset) : 0u;
        case "ItemSearch":
          var search = AgentContext.Instance();
          var searchItem = search != null ? search->UpdateCheckerParam : 0;
          return searchItem > 0 ? (ulong)searchItem : 0u;
        case "RecipeNote":
          var recipe = AgentRecipeNote.Instance();
          return recipe != null ? recipe->ContextMenuResultItemId : 0u;
        default:
          return this.GameGui.HoveredItem;
      }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A managed item lookup failure must not interrupt Chat 2's context menu.")]
    private void DrawChatTwoItemSearch(ItemPayload payload)
    {
      try
      {
        var itemId = NormalizeContextItemId(payload.RawItemId);
        if (itemId == 0 || this.DataManager.Excel.GetSheet<Item>().GetRowOrDefault(itemId) is not { } item)
        {
          return;
        }

        ImGui.BeginDisabled(item.IsUntradable);
        try
        {
          if (ImGui.Selectable(ContextMenuSearchLabel))
          {
            this.OpenContextMenuItem(itemId);
          }
        }
        finally
        {
          ImGui.EndDisabled();
        }
      }
      catch (Exception ex)
      {
        this.Log.Warning(ex, "DMBF could not resolve the Chat 2 context-menu item.");
      }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Context menu callback should log and continue without breaking the plugin UI.")]
    private void OpenContextMenuItem(uint itemId)
    {
      try
      {
        this.marketBoardWindow.IsOpen = true;
        this.marketBoardWindow.ChangeSelectedItem(itemId);
      }
      catch (Exception ex)
      {
        this.Log.Error(ex, "DMBF could not open the market search for item {0}.", itemId);
      }
    }

    private void OnOpenMarketBoardCommand(string command, string arguments)
    {
      if (!string.IsNullOrEmpty(arguments))
      {
        if (uint.TryParse(arguments, out var itemId))
        {
          this.marketBoardWindow.ChangeSelectedItem(itemId);
          this.marketBoardWindow.IsOpen = true;
        }
        else
        {
          this.marketBoardWindow.SearchString = arguments;
          this.marketBoardWindow.IsOpen = true;
        }
      }
      else
      {
        this.marketBoardWindow.IsOpen = !this.marketBoardWindow.IsOpen;
      }
    }

    private void DrawUi()
    {
      this.windowSystem.Draw();
    }
  }
}
