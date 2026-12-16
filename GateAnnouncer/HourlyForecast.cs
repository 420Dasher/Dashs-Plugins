namespace GateAnnouncer;

internal static class HourlyForecast
{
    internal static bool IsUpcomingConfirmation(Announcement anchor, DateTimeOffset now)
    {
        var current = GatePrediction.SlotAt(now.ToUnixTimeSeconds());
        var hour = current - GatePrediction.PoolIndex(current) * GatePrediction.SlotSeconds;
        return anchor.IsResolved && anchor.StartsAt == DateTimeOffset.FromUnixTimeSeconds(hour + 3600);
    }

    internal static bool IsReviewWindowOpen(Announcement anchor, DateTimeOffset now) =>
        anchor.IsResolved && anchor.Slot == 0 && now < anchor.StartsAt.AddHours(1);

    internal static bool CanShare(Announcement anchor, string build, PredictionValidation.Progress progress) =>
        anchor.IsResolved && anchor.Slot == 0 && PredictionCompatibility.SharingBlock(build, progress) == null
        && GatePrediction.Predict(anchor.StartsAt.ToUnixTimeSeconds()) == anchor.Gate.Key;
}
