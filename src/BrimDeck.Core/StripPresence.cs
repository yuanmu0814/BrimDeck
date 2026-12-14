namespace BrimDeck.Core;

// How present each reading of the collapsed row is, 0 to 1, easing as readings come and go. Owned by the panel, so that it
// outlives the row, which is built again whenever its width changes.
public sealed class StripPresence
{
    private readonly Dictionary<CompactMonitorItems, Eased> _items = [];
    private CompactMonitorItems _chosen = CompactMonitorItems.None, _arriving = CompactMonitorItems.None;

    // Readings that join the row because their first figures arrived (StripAdmission), not because the settings chose them: the
    // next Set brings them in from nothing with the row's own entrance, while the others slide aside.
    public void Arrive(CompactMonitorItems items) => _arriving |= items;

    // Returns whether anything moves. A new choice of readings (the settings) shows at once; motion: whether the row eases at all
    // (the app's animations).
    public bool Set(CompactMonitorItems chosen, CompactMonitorItems fitting, bool motion = true)
    {
        var arriving = _arriving & chosen;
        bool settled = motion && (chosen & ~arriving) == (_chosen & ~arriving) && _items.Count > 0, moving = false;
        _arriving = CompactMonitorItems.None;
        _chosen = chosen;
        foreach (var item in CompactMonitor.Order)
        {
            if ((chosen & item) == 0) { _items.Remove(item); continue; }
            bool fits = (fitting & item) != 0, arrives = (arriving & item) != 0 && !_items.ContainsKey(item);
            var eased = _items.TryGetValue(item, out var known) ? known : new Eased(fits && !(arrives && motion) ? 1 : 0, Eased.Seconds * .8);
            moving |= eased.Set(fits ? 1 : 0, settled || arrives && motion);
            _items[item] = eased;
        }
        return moving;
    }

    public double At(CompactMonitorItems item, double now) => _items.TryGetValue(item, out var eased) ? Math.Clamp(eased.At(now), 0, 1) : 0;
    public bool Moving(double now)
    {
        // Asked on every frame of a transition; the dictionary's own enumerator allocates nothing.
        foreach (var eased in _items.Values) if (eased.Moving(now)) return true;
        return false;
    }
}

// Which parts of the collapsed row wait for their first figures, and when they join: the temperatures of CPU and GPU, each
// chosen drive letter's box (its space or its drive's busy share, DriveGauge) and its drive's rates and temperature (CompactFigures,
// CompactSources),
// and the lowest device battery. No part shows before its first figure arrives,
// so the row never shows a dash for a sensor still being read, nor builds itself again when the sensor turns out to be missing:
// a machine without one never shows it, and the drives with none of their letters showing are left out. Once a part has shown it
// stays (a figure missing for a moment shows a dash) until its sensor is known to be missing.
public sealed class StripAdmission
{
    public const CompactMonitorItems Later = CompactMonitorItems.Storage | CompactMonitorItems.Power | CompactMonitorItems.Charge | CompactMonitorItems.Frames | CompactMonitorItems.Fans;
    // A part: a ring's temperature (Heat), the GPU's memory share (VideoMemory), a letter's box tracing its space ("C:") or its drive's
    // busy share ("C:" + Busy), its drive's rates ("C:" + Rates) or temperature ("C:" + Heat), or the devices' battery ("").
    public const string Heat = "°", Rates = "↕", Busy = "%";
    // The graphics adapter's dedicated memory share, a part of the GPU reading like its temperature.
    public const string VideoMemory = "vram";
    private readonly HashSet<(CompactMonitorItems Item, string Part)> _seen = [], _showing = [];
    // The physical drive holding each letter, as last read: the row puts the letters of one drive side by side.
    private readonly Dictionary<string, int> _drives = new(StringComparer.OrdinalIgnoreCase);
    // The machine's power draw and its own battery have given a reading, and the sampler has not since found it has none (a battery
    // reading is the machine's own and a desktop never shows one; the power reading stays away on a machine with no source). The frame
    // rate likewise: seen once counted, gone where Windows' frame events cannot be read.
    private bool _powerSeen, _chargeSeen, _framesSeen, _fansSeen;
    // The readings left out of the row as it was last built; the drives and the devices' battery until their first figures.
    public CompactMonitorItems Hidden { get; private set; } = Later;
    // The parts showing, as text: when it changes, the row is built again for the new widths.
    public string Layout { get; private set; } = "";

    // The parts the chosen figures and letters ask for, and whether each is known to be missing.
    private static IEnumerable<(CompactMonitorItems Item, string Part, bool Missing)> Wanted(IEnumerable<CompactReading> readings, MonitorSnapshot? latest, SensorStates states)
    {
        foreach (var reading in readings)
        {
            if (!CompactFigures.Has(reading.Item)) continue;
            bool heat = CompactFigures.Shows(reading, CompactFigures.Temperature);
            if (reading.Item == CompactMonitorItems.Storage)
            {
                // Every letter has its box; its drive's activity (its rates and busy share) and temperature come once, with the first letter
                // chosen on it.
                bool rates = CompactFigures.Shows(reading, CompactFigures.Speed) || CompactFigures.Shows(reading, CompactFigures.Activity);
                var gauge = reading.Gauge ?? DriveGauge.Space;
                var letters = CompactSources.Of(reading);
                foreach (var letter in letters)
                {
                    if (!OnlyHeat(reading) || !CompactSources.HeatMissing(letter, letters, latest, states))
                        yield return (reading.Item, Box(letter, gauge), CompactSources.GaugeMissing(letter, latest, states, gauge));
                    if (rates) yield return (reading.Item, letter + Rates, CompactSources.ActivityMissing(letter, letters, latest, states));
                    if (heat) yield return (reading.Item, letter + Heat, CompactSources.HeatMissing(letter, letters, latest, states));
                }
            }
            else
            {
                if (heat && reading.ShowValue)
                    yield return (reading.Item, Heat, (reading.Item == CompactMonitorItems.Cpu ? states.Cpu : states.Gpu) == SensorState.None);
                if (reading.ShowValue && reading.Item == CompactMonitorItems.Gpu && CompactFigures.Shows(reading, CompactFigures.Vram))
                    yield return (reading.Item, VideoMemory, CompactFigures.MemoryMissing(latest));
            }
        }
    }
    // A letter's box part: its space, or its drive's busy share.
    public static string Box(string letter, DriveGauge gauge) => gauge == DriveGauge.Activity ? letter + Busy : letter;
    private static bool Seen(CompactMonitorItems item, string part, MonitorSnapshot? latest, SensorStates states) => item == CompactMonitorItems.Storage
        ? part.EndsWith(Heat, StringComparison.Ordinal) ? CompactSources.Heat(part[..^Heat.Length], latest) is not null
            : part.EndsWith(Rates, StringComparison.Ordinal) ? CompactSources.Activity(part[..^Rates.Length], latest) is not null
            : part.EndsWith(Busy, StringComparison.Ordinal) ? CompactSources.Activity(part[..^Busy.Length], latest) is not null
            : CompactSources.Share(part, latest) is not null
        : part == VideoMemory ? CompactFigures.Memory(item, latest) is not null : CompactFigures.Heat(item, latest) is not null;

    // Whether a part of a reading shows: a ring's temperature (Heat) or the GPU's memory (VideoMemory), a letter's box or its drive's
    // rates or temperature.
    public bool Shows(CompactMonitorItems item, string part) => _showing.Contains((item, part));
    // The drive letters that show, of those chosen: a letter whose box shows, the letters of one physical drive together, in the
    // order of each drive's first letter.
    public IReadOnlyList<string> Letters(CompactReading drives)
    {
        return [.. LetterGroups(drives).SelectMany(group => group)];
    }

    private static bool OnlyHeat(CompactReading reading) => reading.ShowValue && CompactFigures.Of(reading) is [CompactFigures.Temperature];

    public IEnumerable<string[]> LetterGroups(CompactReading drives)
    {
        var gauge = drives.Gauge ?? DriveGauge.Space;
        var shown = CompactSources.Of(drives).Where(letter => Shows(CompactMonitorItems.Storage, Box(letter, gauge))
            && (!OnlyHeat(drives) || Shows(CompactMonitorItems.Storage, letter + Heat)));
        return shown.GroupBy(letter => DriveOf(letter) is { } drive ? "#" + drive : letter).Select(group => group.ToArray());
    }
    // The physical drive holding a letter's volume, as last read; null while not known.
    public int? DriveOf(string letter) => _drives.TryGetValue(letter, out int drive) ? drive : null;

    // Whether the system must still be read for the row although it does not show the drives yet, only because their first
    // figures have not come. Without this a row showing only the drives would have no width, so no readings would be asked for,
    // so the first figure would never come. False once each part is known to be missing, so a machine without them stops asking.
    // The battery is the devices', so the system is never read for it.
    public bool Awaits(IReadOnlyList<CompactReading> readings, MonitorSnapshot? latest, SensorStates states)
    {
        var pending = CompactMonitor.Shown(readings) & Hidden;
        if ((pending & CompactMonitorItems.Power) != 0 && states.Power != SensorState.None) return true;
        if ((pending & CompactMonitorItems.Charge) != 0 && states.Charge != SensorState.None) return true;
        if ((pending & CompactMonitorItems.Frames) != 0 && states.Frames != SensorState.None) return true;
        if ((pending & CompactMonitorItems.Fans) != 0 && states.Fans != SensorState.None) return true;
        if ((pending & CompactMonitorItems.Storage) == 0) return false;
        return Wanted(readings.Where(reading => reading.Item == CompactMonitorItems.Storage), latest, states).Any(part => !part.Missing);
    }

    // The readings to leave out for this snapshot and the sensors' states, and those that join now (Hidden before, not now).
    public (CompactMonitorItems Hidden, CompactMonitorItems Arriving) Update(MonitorSnapshot? latest, IReadOnlyList<CompactReading> readings, SensorStates states)
    {
        _showing.Clear();
        var hidden = Later;
        var layout = new System.Text.StringBuilder();
        foreach (var (item, part, missing) in Wanted(readings, latest, states))
        {
            if (Seen(item, part, latest, states)) _seen.Add((item, part));
            if (missing || !_seen.Contains((item, part))) continue;
            _showing.Add((item, part));
            hidden &= ~item;
            layout.Append((int)item).Append(part).Append(' ');
        }
        // A reading of the machine's own: seen once it gives a figure, gone once the sampler knows there is none.
        if (latest?.Power.HasValue == true || states.Power == SensorState.Found) _powerSeen = true; else if (states.Power == SensorState.None) _powerSeen = false;
        if (latest?.Battery.HasValue == true || states.Charge == SensorState.Found) _chargeSeen = true; else if (states.Charge == SensorState.None) _chargeSeen = false;
        if (latest?.Frames.HasValue == true) _framesSeen = true; else if (states.Frames == SensorState.None) _framesSeen = false;
        if (latest?.Fans.HasValue == true) _fansSeen = true; else if (states.Fans == SensorState.None) _fansSeen = false;
        // Only for readings the row chooses: one it does not show must not rebuild the row when its first figure comes.
        var chosen = CompactMonitor.Shown(readings);
        if (_powerSeen && (chosen & CompactMonitorItems.Power) != 0) { hidden &= ~CompactMonitorItems.Power; layout.Append((int)CompactMonitorItems.Power).Append(' '); }
        if (_chargeSeen && (chosen & CompactMonitorItems.Charge) != 0) { hidden &= ~CompactMonitorItems.Charge; layout.Append((int)CompactMonitorItems.Charge).Append(' '); }
        if (_framesSeen && (chosen & CompactMonitorItems.Frames) != 0) { hidden &= ~CompactMonitorItems.Frames; layout.Append((int)CompactMonitorItems.Frames).Append(' '); }
        if (_fansSeen && (chosen & CompactMonitorItems.Fans) != 0) { hidden &= ~CompactMonitorItems.Fans; layout.Append((int)CompactMonitorItems.Fans).Append(' '); }
        // The drive each chosen letter lies on, once read; the row is built again when a letter joins another's drive.
        foreach (var letter in readings.Where(reading => reading.Item == CompactMonitorItems.Storage).SelectMany(CompactSources.Of))
        {
            if (CompactSources.DriveOf(letter, latest) is { } drive) _drives[letter] = drive;
            // An empty sample can be temporary. Drop the mapping once the disks were read or confirmed absent.
            else if (latest is { Storage.Count: > 0 } || states.Storage == SensorState.None) _drives.Remove(letter);
        }
        foreach (var (letter, drive) in _drives.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)) layout.Append(letter).Append('#').Append(drive).Append(' ');
        var arriving = Hidden & ~hidden;
        Hidden = hidden;
        Layout = layout.ToString();
        return (hidden, arriving);
    }
}
