namespace BrimDeck.Core;

// Raw 64-bit octets per physical interface. A short-lived rate baseline may be discarded when the
// panel sleeps. The last absolute counters stay here so the next sample can recover the gap.
public readonly record struct TrafficCounter(ulong Received, ulong Sent);

public readonly record struct TrafficInterval(long Start, long End, double Received, double Sent,
    bool EstimateReceived = false, bool EstimateSent = false);

public readonly record struct TrafficTotals(double Received, double Sent, double EstimatedReceived, double EstimatedSent)
{
    // Windows only fills the part of a period before the first local observation.
    public TrafficTotals WithHistory(double received, double sent) =>
        new(Received + received, Sent + sent, EstimatedReceived + received, EstimatedSent + sent);
}

// Unix milliseconds throughout. The same bounded history serves Today and all three rolling periods.
// No addresses, network names, application names or individual transfers are stored.
public sealed class TrafficLedger
{
    private const long Slot = 5 * 60_000, Retention = 30L * 86_400_000;
    public long Since { get; set; }
    public long At { get; set; }
    public long Boot { get; set; }
    public Dictionary<ulong, TrafficCounter> Adapters { get; set; } = [];
    public List<TrafficInterval> Intervals { get; set; } = [];

    public bool Valid(long now)
    {
        if (Since <= 0 || Since > At || At > now || Boot <= 0 || Boot > At ||
            Adapters is null || Intervals is null) return false;
        long previous = Since;
        foreach (var row in Intervals)
        {
            if (row.Start < previous || row.End <= row.Start || row.End > At ||
                !double.IsFinite(row.Received) || !double.IsFinite(row.Sent) || row.Received < 0 || row.Sent < 0) return false;
            previous = row.End;
        }
        return true;
    }

    // The caller hands over a fresh table on each successful read. A new interface is baselined
    // independently. A disappearing interface, reset or failed read must not subtract other traffic.
    public void Observe(long now, long boot, long midnight, Dictionary<ulong, TrafficCounter> current)
    {
        if (current.Count == 0 || now <= At) return;
        bool first = At == 0;
        // Only use a full boot's counters when that boot actually belongs in the period. On a first
        // launch after a multi-day uptime we don't know how much had already moved at midnight.
        bool fromBoot = first ? boot >= midnight : boot > At && boot - Boot > 60_000;
        long start = fromBoot ? boot : first ? now : At;
        if (first) Since = start;
        double received = 0, sent = 0;
        foreach (var (id, counter) in current)
        {
            TrafficCounter before = default;
            if (!fromBoot && !Adapters.TryGetValue(id, out before)) continue;
            if (counter.Received >= before.Received) received += counter.Received - before.Received;
            if (counter.Sent >= before.Sent) sent += counter.Sent - before.Sent;
        }
        if (now > start) Append(new(start, now, received, sent));
        At = now;
        Boot = boot;
        Adapters = current;
    }

    private void Append(TrafficInterval next)
    {
        // Keep a boundary-crossing observation separate. That way a local midnight cuts through
        // at most one sampling tick, even when many hours of traffic have been coalesced.
        if (Intervals.Count > 0 && Intervals[^1] is var last && last.End == next.Start &&
            !last.EstimateReceived && !last.EstimateSent && last.Start / Slot == (next.End - 1) / Slot)
        {
            Intervals[^1] = last with { End = next.End, Received = last.Received + next.Received, Sent = last.Sent + next.Sent };
            return;
        }
        Intervals.Add(next);
        int expired = 0;
        while (expired < Intervals.Count && Intervals[expired].End <= next.End - Retention) expired++;
        if (expired > 0) Intervals.RemoveRange(0, expired);
    }

    public TrafficTotals SinceTime(long start)
    {
        double down = 0, up = 0, estimatedDown = 0, estimatedUp = 0;
        for (int i = Intervals.Count - 1; i >= 0; i--)
        {
            var row = Intervals[i];
            if (row.End <= start) break;
            // Split a gap across the boundary by elapsed time. Flag a partial long interval, e.g.
            // a suspended session spanning midnight, rather than charging it all to the new day.
            double share = row.Start >= start ? 1 : (double)(row.End - start) / (row.End - row.Start);
            bool split = share < 1 && row.End - row.Start > 10_000;
            down += row.Received * share;
            up += row.Sent * share;
            if (row.EstimateReceived || split) estimatedDown += row.Received * share;
            if (row.EstimateSent || split) estimatedUp += row.Sent * share;
        }
        return new(down, up, estimatedDown, estimatedUp);
    }
}
