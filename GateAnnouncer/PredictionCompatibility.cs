namespace GateAnnouncer;

internal static class PredictionCompatibility
{
    // Explicitly approved after 60 live matches, with all nine GATE and time-slot combinations covered.
    private const string ApprovedBuild = "2026.11.25.0000.0000";
    private const string ApprovedModel = "7.4-pools-e3cecea";

    internal static bool IsApproved(string build, string model) => build == ApprovedBuild && model == ApprovedModel;

    internal static string? SharingBlock(string build, PredictionValidation.Progress progress)
    {
        if (!IsApproved(build, GatePrediction.Revision))
            return "Forecast sharing is unavailable for this game build.";
        if (progress.DriftDetected || progress.Mismatched > 0 || progress.Conflicting > 0)
            return "Forecast sharing is paused because Keeper observations differed or conflicted.";
        if (progress.HistoryUnavailable)
            return "Forecast sharing is paused because prediction history could not be verified.";
        return null;
    }
}
