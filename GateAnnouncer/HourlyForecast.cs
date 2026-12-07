namespace GateAnnouncer;

internal static class HourlyForecast
{
    internal static bool IsReviewWindowOpen(Announcement anchor, DateTimeOffset now) =>
        anchor.IsResolved && anchor.Slot == 0 && now < anchor.StartsAt.AddHours(1);

    internal static bool CanShare(Announcement anchor, string build, PredictionValidation.Progress progress) =>
        anchor.IsResolved && anchor.Slot == 0 && ModelIsValidated(build, progress)
        && GatePrediction.Predict(anchor.StartsAt.ToUnixTimeSeconds()) == anchor.Gate.Key;

    internal static bool ModelIsValidated(string build, PredictionValidation.Progress progress) =>
        !string.IsNullOrWhiteSpace(build) && build != "unknown" && progress.Observed >= GatePrediction.ValidationTarget
        && progress.Covered == 9 && progress.Mismatched == 0 && progress.Conflicting == 0;
}
