using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace RetainerUndercut.Windows;

internal static class RunActionButtons
{
    public static (bool Preview, bool Apply) Draw(bool canStart, bool fillWidth = false)
    {
        const string previewLabel = "Run Preview";
        const string applyLabel = "Apply Prices";
        var style = ImGui.GetStyle();
        var availableWidth = ImGui.GetContentRegionAvail().X;
        var labelWidth = MathF.Max(ImGui.CalcTextSize(previewLabel).X, ImGui.CalcTextSize(applyLabel).X);
        var minimumWidth = MathF.Ceiling(labelWidth + 2f * style.FramePadding.X);
        var halfWidth = MathF.Floor((availableWidth - style.ItemSpacing.X) / 2f);
        var fitSideBySide = halfWidth >= minimumWidth;
        var width = fillWidth ? (fitSideBySide ? halfWidth : MathF.Max(1f, availableWidth)) : minimumWidth;
        var size = new Vector2(width, ImGui.GetFrameHeight());

        ImGui.BeginDisabled(!canStart);
        ImGui.PushStyleVar(ImGuiStyleVar.ButtonTextAlign, new Vector2(0.5f));
        try
        {
            var preview = ImGui.Button(previewLabel, size);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Check listings without changing prices.");

            if (fitSideBySide)
                ImGui.SameLine();

            var apply = ImGui.Button(applyLabel, size);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Start a live repricing run for this scope.");

            return (preview, apply);
        }
        finally
        {
            ImGui.PopStyleVar();
            ImGui.EndDisabled();
        }
    }
}
