namespace GateAnnouncer;

internal enum KeeperLine
{
    Other,
    Event,
    Clock,
}

internal sealed class KeeperConversation(nint addon, ulong keeper)
{
    private (Gate Gate, uint Venue)? upcoming;
    private (uint Venue, int Hour, int Minute, string Display, DateTimeOffset ObservedAt)? clock;

    internal nint Addon { get; } = addon;
    internal ulong Keeper { get; private set; } = keeper;
    internal string? LastPage { get; set; }
    internal bool Completed { get; private set; }
    internal bool HasEvent => upcoming.HasValue;

    internal bool TryCarryEventFrom(KeeperConversation previous)
    {
        if (Keeper == 0 || Keeper != previous.Keeper || previous.Completed || upcoming.HasValue
            || previous.upcoming is not { } actor || clock?.Venue != actor.Venue)
            return false;

        upcoming = actor;
        return true;
    }

    internal bool TryBindKeeper(ulong candidate)
    {
        if (Keeper == 0)
            Keeper = candidate;
        return candidate == 0 || candidate == Keeper;
    }

    internal KeeperLine Observe(GateDialogue catalog, string text, DateTimeOffset observedAt, bool clockOnly = false)
    {
        if (!clockOnly && catalog.TryActor(text, out var actor))
        {
            if (upcoming is { } previous && previous != actor)
                clock = null;
            upcoming = actor;
            return KeeperLine.Event;
        }

        if (catalog.ParseTime(text) is not { } parsed)
            return KeeperLine.Other;

        if (clock is not { } previousClock ||
            (previousClock.Venue, previousClock.Hour, previousClock.Minute) != (parsed.Venue, parsed.Hour, parsed.Minute))
            clock = (parsed.Venue, parsed.Hour, parsed.Minute, parsed.Display, observedAt);
        return KeeperLine.Clock;
    }

    internal (Gate Gate, DateTimeOffset StartsAt, string Display, uint Venue)? Resolve(DateTimeOffset now, TimeZoneInfo zone)
    {
        var upcomingGate = FindUpcoming(now, zone);
        if (upcomingGate is not { } match || !match.Gate.Slots.Contains(match.StartsAt.Minute))
            return null;

        Completed = true;
        return match;
    }

    internal (Gate Gate, DateTimeOffset StartsAt, string Display, uint Venue)? FindUpcoming(DateTimeOffset now, TimeZoneInfo zone)
    {
        if (Completed || upcoming is not { } actor || clock is not { } time || actor.Venue != time.Venue)
            return null;

        var start = GateDialogue.ResolveStart(time.Hour, time.Minute, time.ObservedAt, zone);
        if (start is not { } startsAt || startsAt <= now)
            return null;

        return (actor.Gate, startsAt, time.Display, time.Venue);
    }
}
