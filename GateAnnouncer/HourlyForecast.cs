namespace GateAnnouncer;

internal static class HourlyForecast
{
    internal static bool IsAutomaticWindow(Announcement anchor, DateTimeOffset now) =>
        anchor.Slot == 0 && anchor.StartsAt > now && anchor.StartsAt - now <= TimeSpan.FromMinutes(10);

    internal static bool WasConfirmedSlotSent(Configuration config, Announcement anchor, string destination) =>
        config.WasSingleSlotSubmitted(anchor.Character, anchor.World, destination, anchor.StartsAt.ToUnixTimeSeconds())
        || config.HasForecastCoverage(anchor.Character, anchor.World, destination, anchor.StartsAt.ToUnixTimeSeconds(), confirmed: true);

    internal static bool IsReviewWindowOpen(Announcement anchor, DateTimeOffset now) =>
        anchor.IsResolved && anchor.Slot == 0 && now < anchor.StartsAt.AddHours(1);

    internal static bool CanShare(Announcement anchor, string build, PredictionValidation.Progress progress) =>
        anchor.IsResolved && anchor.Slot == 0 && PredictionCompatibility.SharingBlock(build, progress) == null
        && GatePrediction.Predict(anchor.StartsAt.ToUnixTimeSeconds()) == anchor.Gate.Key;
}
