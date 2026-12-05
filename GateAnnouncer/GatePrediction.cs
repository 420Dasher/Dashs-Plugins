namespace GateAnnouncer;

// Based on rooroodev/ffxivgateschedule, commit e3cecea1dcd146ce7c1072e9380917441706e164.
// See THIRD-PARTY-NOTICES.txt for the MIT notice.
internal static class GatePrediction
{
    internal const int SlotSeconds = 1200;
    internal const int ValidationTarget = 60;
    internal const string Revision = "7.4-pools-e3cecea";
    private static readonly (uint Gate, uint Weight)[][] Pools =
    [
        [(8, 32), (3, 33), (7, 35)],
        [(2, 45), (9, 33), (8, 22)],
        [(9, 12), (7, 13), (8, 75)],
    ];

    internal static long SlotAt(long seconds) => seconds - ((seconds % SlotSeconds + SlotSeconds) % SlotSeconds);

    internal static int PoolIndex(long slot) => (int)((slot / SlotSeconds % 3 + 3) % 3);

    internal static uint FirstDraw(long slot)
    {
        // The freshly seeded Xorshift128 state has three zero words.
        var seed = unchecked((uint)slot);
        var t = seed ^ (seed << 11);
        return t ^ (t >> 8);
    }

    internal static uint Predict(long slot) => Select(PoolIndex(slot), FirstDraw(slot));

    internal static uint Select(int index, uint draw)
    {
        var roll = draw % 100u;
        foreach (var (gate, weight) in Pools[index])
        {
            if (roll < weight)
                return gate;
            roll -= weight;
        }
        throw new InvalidOperationException("The GATE weights must total 100.");
    }
}
