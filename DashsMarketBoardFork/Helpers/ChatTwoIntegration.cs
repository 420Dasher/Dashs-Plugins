// <copyright file="ChatTwoIntegration.cs" company="Florian Maunier">
// Copyright (c) Florian Maunier. All rights reserved.
// </copyright>

namespace MarketBoardPlugin.Helpers
{
  using System;
  using Dalamud.Game.Text.SeStringHandling;
  using Dalamud.Game.Text.SeStringHandling.Payloads;
  using Dalamud.Plugin;
  using Dalamud.Plugin.Ipc;
  using Dalamud.Plugin.Ipc.Exceptions;
  using Dalamud.Plugin.Services;

  internal sealed class ChatTwoIntegration : IDisposable
  {
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly Action<ItemPayload> drawItemSearch;
    private readonly ICallGateSubscriber<string> register;
    private readonly ICallGateSubscriber<string, object?> unregister;
    private readonly ICallGateSubscriber<object?> available;
    private readonly ICallGateSubscriber<string, PlayerPayload?, ulong, Payload?, SeString?, SeString?, object?> invoke;
    private volatile bool enabled;
    private volatile bool disposed;
    private string? registrationId;

    internal ChatTwoIntegration(IDalamudPluginInterface pluginInterface, IFramework framework, IPluginLog log, Action<ItemPayload> drawItemSearch, bool enabled)
    {
      this.framework = framework;
      this.log = log;
      this.drawItemSearch = drawItemSearch;
      this.enabled = enabled;

      this.register = pluginInterface.GetIpcSubscriber<string>("ChatTwo.Register");
      this.unregister = pluginInterface.GetIpcSubscriber<string, object?>("ChatTwo.Unregister");
      this.available = pluginInterface.GetIpcSubscriber<object?>("ChatTwo.Available");
      this.invoke = pluginInterface.GetIpcSubscriber<string, PlayerPayload?, ulong, Payload?, SeString?, SeString?, object?>("ChatTwo.Invoke");

      this.invoke.Subscribe(this.DrawContextMenu);
      this.available.Subscribe(this.RefreshRegistration);
      this.RefreshRegistration();
    }

    public void Dispose()
    {
      this.disposed = true;
      this.available.Unsubscribe(this.RefreshRegistration);
      this.invoke.Unsubscribe(this.DrawContextMenu);
      _ = this.framework.RunOnFrameworkThread(this.RemoveRegistration);
    }

    internal void SetEnabled(bool enabled)
    {
      if (this.enabled != enabled)
      {
        this.enabled = enabled;
        this.RefreshRegistration();
      }
    }

    private void RefreshRegistration()
    {
      // Chat 2 enumerates its registered entries while drawing the menu.
      _ = this.framework.RunOnFrameworkThread(this.ApplyRegistration);
    }

    private void ApplyRegistration()
    {
      if (this.disposed)
      {
        return;
      }

      this.RemoveRegistration();
      if (!this.enabled)
      {
        return;
      }

      try
      {
        this.registrationId = this.register.InvokeFunc();
      }
      catch (IpcNotReadyError)
      {
        // Chat 2 is optional. Its Available event covers a later load.
      }
      catch (IpcError ex)
      {
        this.log.Warning(ex, "DMBF could not register with Chat 2.");
      }
    }

    private void RemoveRegistration()
    {
      if (this.registrationId is not { } id)
      {
        return;
      }

      this.registrationId = null;
      try
      {
        this.unregister.InvokeAction(id);
      }
      catch (IpcNotReadyError)
      {
        // Chat 2 already unloaded and cleared its registrations.
      }
      catch (IpcError ex)
      {
        this.log.Warning(ex, "DMBF could not unregister from Chat 2.");
      }
    }

    private void DrawContextMenu(string id, PlayerPayload? sender, ulong contentId, Payload? payload, SeString? senderString, SeString? content)
    {
      if (!this.disposed && this.enabled && this.registrationId != null && id == this.registrationId && payload is ItemPayload item)
      {
        this.drawItemSearch(item);
      }
    }
  }
}
