using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using BrimDeck.Core;
using Windows.Networking.Connectivity;

namespace BrimDeck.Native;

// Totals follow the same physical interfaces as the live rate. Windows' data usage history can
// miss much of a sustained transfer. Consult it only for time before the first local observation.
internal sealed class TrafficRecord
{
    private const uint Ethernet = 6;
    private const long SaveInterval = 180_000;
    private static string FilePath => Path.Combine(LocalDataFolder.Current.Root, "network-traffic-v1.json");
    private TrafficLedger? _ledger;
    private long _savedAt;
    private sealed record History(TrafficPeriod Period, long Start, double Received, double Sent);
    private volatile History? _history;
    private int _reading;
    private long _askedAt;
    private TrafficPeriod _askedFor;

    // GetTickCount64 includes time asleep. Environment.TickCount64 on recent .NET versions can exclude it.
    [DllImport("kernel32.dll")] private static extern ulong GetTickCount64();

    public TrafficTotals Sample(TrafficPeriod period, Dictionary<ulong, TrafficCounter> counters)
    {
        var time = DateTimeOffset.Now;
        long now = time.ToUnixTimeMilliseconds();
        long midnight = TrafficPeriods.Start(TrafficPeriod.Today, time).ToUnixTimeMilliseconds();
        var ledger = _ledger ??= Load(now);
        long before = ledger.At;
        ledger.Observe(now, now - (long)GetTickCount64(), midnight, counters);
        if (now - _savedAt >= SaveInterval || before < midnight) Save();

        long start = period == TrafficPeriod.Today ? midnight : TrafficPeriods.Start(period, time).ToUnixTimeMilliseconds();
        var totals = ledger.SinceTime(start);
        if (start >= ledger.Since) return totals;

        // For Today the historical prefix has fixed endpoints. Other windows slide forward.
        var history = _history;
        if (history is not null && history.Period == period && history.Start == start)
            return totals.WithHistory(history.Received, history.Sent);
        if ((_askedFor != period || now - _askedAt >= 30_000) && Interlocked.CompareExchange(ref _reading, 1, 0) == 0)
        {
            _askedFor = period;
            _askedAt = now;
            var until = DateTimeOffset.FromUnixTimeMilliseconds(ledger.Since);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (Read(DateTimeOffset.FromUnixTimeMilliseconds(start), until) is { } sums)
                        _history = new(period, start, sums.Received, sums.Sent);
                }
                finally { Volatile.Write(ref _reading, 0); }
            });
        }
        return history is not null && history.Period == period && Math.Abs(history.Start - start) < 60_000
            ? totals.WithHistory(history.Received, history.Sent) : totals;
    }

    private static TrafficLedger Load(long now)
    {
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<TrafficLedger>(File.ReadAllBytes(FilePath)) is { } ledger &&
                ledger.Valid(now)) return ledger;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { MonitorLog.Note("network traffic", ex); }
        return new();
    }

    // A checkpoint holds the counters and their matching intervals together. If the app closes
    // between checkpoints, the next reading recovers the outstanding bytes from the same boot.
    public void Save()
    {
        if (_ledger is not { } ledger || ledger.At == _savedAt) return;
        _savedAt = ledger.At;
        try
        {
            string path = FilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(ledger));
            File.Move(path + ".tmp", path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { MonitorLog.Note("network traffic", ex); }
    }

    private static (double Received, double Sent)? Read(DateTimeOffset start, DateTimeOffset end)
    {
        try
        {
            var states = new NetworkUsageStates { Roaming = TriStates.DoNotCare, Shared = TriStates.DoNotCare };
            double received = 0, sent = 0;
            foreach (var profile in NetworkInformation.GetConnectionProfiles())
            {
                if (!Counts(profile)) continue;
                foreach (var usage in profile.GetNetworkUsageAsync(start, end, DataUsageGranularity.Total, states).AsTask().GetAwaiter().GetResult())
                { received += usage.BytesReceived; sent += usage.BytesSent; }
            }
            return (received, sent);
        }
        catch (Exception) { return null; }
    }

    private static bool Counts(ConnectionProfile profile)
    {
        try { return profile.IsWlanConnectionProfile || profile.IsWwanConnectionProfile || profile.NetworkAdapter?.IanaInterfaceType == Ethernet; }
        catch (Exception) { return false; }
    }
}
