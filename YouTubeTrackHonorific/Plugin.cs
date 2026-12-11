using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using System;

namespace YouTubeTrackHonorific;

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/yth";
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commands;
    private readonly MediaMonitor monitor = new();
    private readonly WindowSystem windows = new(nameof(YouTubeTrackHonorific));
    private readonly DiagnosticsWindow diagnostics;

    public Plugin(IDalamudPluginInterface pluginInterface, ICommandManager commands)
    {
        this.pluginInterface = pluginInterface;
        this.commands = commands;
        diagnostics = new DiagnosticsWindow(monitor);
        windows.AddWindow(diagnostics);

        if (!commands.AddHandler(Command, new CommandInfo((_, _) => Open())
            {
                HelpMessage = "Open YouTubeTrackHonorific playback diagnostics."
            }))
        {
            monitor.Dispose();
            throw new InvalidOperationException("The /yth command is already registered.");
        }

        pluginInterface.UiBuilder.Draw += windows.Draw;
        pluginInterface.UiBuilder.OpenMainUi += Open;
        pluginInterface.UiBuilder.OpenConfigUi += Open;
    }

    private void Open() => diagnostics.IsOpen = true;

    public void Dispose()
    {
        pluginInterface.UiBuilder.Draw -= windows.Draw;
        pluginInterface.UiBuilder.OpenMainUi -= Open;
        pluginInterface.UiBuilder.OpenConfigUi -= Open;
        commands.RemoveHandler(Command);
        windows.RemoveAllWindows();
        monitor.Dispose();
    }
}
