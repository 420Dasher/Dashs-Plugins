using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using System.Numerics;
using System.Text;

namespace YouTubeTrackHonorific;

internal sealed class DiagnosticsWindow : Window
{
    private readonly MediaMonitor monitor;

    public DiagnosticsWindow(MediaMonitor monitor)
        : base("YouTubeTrackHonorific DEV1###YouTubeTrackHonorific.Diagnostics")
    {
        this.monitor = monitor;
        Size = new Vector2(640, 430);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void Draw()
    {
        var view = monitor.View;
        ImGui.TextWrapped(view.Status);
        if (ImGui.Button("Refresh"))
            monitor.Refresh();
        ImGui.SameLine();
        if (ImGui.Button("Mark fixture"))
            monitor.MarkFixture();
        ImGui.SameLine();
        if (ImGui.Button("Copy redacted report"))
            CopyReport(view);

        ImGui.Separator();
        ImGui.TextUnformatted($"Sessions ({view.Sessions.Length})");
        foreach (var session in view.Sessions)
            ImGui.TextWrapped(session.Summary + session.Position);
        ImGui.TextDisabled("Field numbers change when Windows sends different text. Hints are unverified.");

        ImGui.Separator();
        ImGui.TextUnformatted("Recent events (newest first)");
        if (ImGui.BeginChild("History"))
        {
            foreach (var item in view.History)
                ImGui.TextWrapped(item);
        }
        ImGui.EndChild();
    }

    private static void CopyReport(MonitorView view)
    {
        var report = new StringBuilder("YouTubeTrackHonorific DEV1 — redacted Windows media report");
        report.AppendLine().AppendLine(view.Status);
        foreach (var row in view.Sessions)
            report.AppendLine(row.Summary + row.Position);
        report.AppendLine().AppendLine("Recent events (newest first)");
        foreach (var item in view.History)
            report.AppendLine(item);
        ImGui.SetClipboardText(report.ToString());
    }
}
