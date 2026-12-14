using BrimDeck.Core;

namespace BrimDeck.Native;

// The drives' activity (DiskActivities): Windows' PhysicalDisk counters, the share of time each physical drive was busy and the
// bytes it read and wrote per second. The counters are statistics Windows keeps for every request; reading them sends nothing to
// a drive, so an idle drive stays asleep. They are in a query of their own, and only while something shows them: they leave it as
// soon as nothing does, and while the sampler rests, so the first rate after a pause covers a fresh window and not the whole pause
// (a rate needs two collections, the first reading after joining is none). Belongs to the sampling thread.
internal sealed class DiskActivityReader(PdhQuery? pdh)
{
    private bool _added, _available;
    private volatile SensorState _state = SensorState.Unknown;
    // Whether the counters can be read on this machine: None where the query or the idle time counter is missing.
    public SensorState State => _state;

    // The activity by drive number from this tick's collection; null while not wanted, before the second collection, or when the
    // collection failed.
    public IReadOnlyDictionary<int, DiskActivity>? Sample(bool wanted)
    {
        if (pdh is null || !pdh.IsOpen) { _state = SensorState.None; return null; }
        if (!wanted) { Rest(); return null; }
        if (!_added)
        {
            _added = true;
            // The idle time is what the drive's share comes from; the rates are read where they are found.
            _available = pdh.Add(DiskActivities.IdlePath);
            pdh.Add(DiskActivities.ReadPath); pdh.Add(DiskActivities.WritePath);
            if (!_available) _state = SensorState.None;
        }
        if (!_available || !pdh.Collect()) return null;
        var idle = pdh.Read(DiskActivities.IdlePath);
        if (idle.Count == 0) return null;
        var read = DiskActivities.FromCounters(idle, pdh.Read(DiskActivities.ReadPath), pdh.Read(DiskActivities.WritePath));
        if (read.Count == 0) return null;
        _state = SensorState.Found;
        return read;
    }

    // The counters leave the query; the state stays, so the row keeps knowing whether there is anything to read.
    public void Rest()
    {
        if (!_added || pdh is null) return;
        pdh.Remove(DiskActivities.IdlePath); pdh.Remove(DiskActivities.ReadPath); pdh.Remove(DiskActivities.WritePath);
        _added = false;
    }
}
