using Dalamud.Game.Text.SeStringHandling;

namespace GateAnnouncer;

internal sealed record HourlyForecast(Announcement Anchor, DictionaryEntry AtTwenty, DictionaryEntry AtForty)
{
    private const string Introduction = "Here's what's coming up at the Gold Saucer this hour! ";
    private const string Confirmed = "Keeper confirmed :00 — ";
    private const string Predicted = "Forecast :20 — ";
    private const string Then = ", then :40 — ";

    internal bool IsResolved => AtTwenty.Text != null && AtForty.Text != null;

    internal static bool IsReviewWindowOpen(Announcement anchor, DateTimeOffset now) =>
        anchor.IsResolved && anchor.Slot == 0 && now < anchor.StartsAt.AddHours(1);

    internal static bool CanShare(Announcement anchor, string build, PredictionValidation.Progress progress) =>
        anchor.IsResolved && anchor.Slot == 0 && !string.IsNullOrWhiteSpace(build) && build != "unknown"
        && progress.Observed >= GatePrediction.ValidationTarget && progress.Covered == 9
        && progress.Mismatched == 0 && progress.Conflicting == 0
        && GatePrediction.Predict(anchor.StartsAt.ToUnixTimeSeconds()) == anchor.Gate.Key;

    internal SeString Build(bool includeConfirmed)
    {
        var message = new SeStringBuilder().AddText(Introduction);
        if (includeConfirmed)
            message.AddText(Confirmed).Add(Anchor.Title.Payload()).AddText(". ");
        return message.AddText(Predicted).Add(AtTwenty.Payload())
            .AddText(Then).Add(AtForty.Payload()).AddText(".").Build();
    }

    internal string Preview(bool includeConfirmed) => Introduction
        + (includeConfirmed ? $"{Confirmed}{Anchor.Title.Text}. " : "")
        + $"{Predicted}{AtTwenty.Text}{Then}{AtForty.Text}.";
}
