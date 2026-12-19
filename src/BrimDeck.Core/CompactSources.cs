namespace BrimDeck.Core;

// The sensors behind the collapsed row's temperatures and drives, as the sampler knows them: the processor's thermal zones, the
// graphics adapters, the drives listed, and the drives' temperatures.
public readonly record struct SensorStates(SensorState Cpu, SensorState Gpu, SensorState Storage, SensorState DiskTemperatures)
{
    // Whether the machine gives a power reading (PowerResolver), and whether it has a battery of its own (BatteryModel).
    public SensorState Power { get; init; }
    public SensorState Charge { get; init; }
    // Whether frame rates can be read (FrameRates): by event tracing, or else by capturing the screen.
    public SensorState Fans { get; init; }
    public SensorState Frames { get; init; }
    // Whether the drives' activity can be read (Windows' PhysicalDisk counters): None where the counters are missing.
    public SensorState DiskActivity { get; init; }
    public static SensorStates Unknown => default;
}

// What CPU, GPU and the drives show after their glyph in the collapsed row (CompactReading.Figures): the share in use, the
// temperature, or both, the share above the temperature in two smaller lines or, when chosen (CompactReading.FiguresInLine),
// side by side in the row's type. The graphics adapter also offers the share of its dedicated memory in use (Vram), between the
// two; three figures always sit side by side, as three lines would not fit the row. A temperature or a memory share the machine
// cannot read is left out, so a reading set to show only that shows its glyph alone. The drives offer their physical drive's read
// and write rates (Speed, two figures, read above write), each letter's share of space in use (Space), their physical drive's busy
// share (Activity) and its temperature (a solid-state drive's only), whatever their boxes trace (CompactReading.Gauge). Their
// "Usage" was the share the boxes traced, read as Space or Activity (SettingsMigrations.DriveFigures).
public static class CompactFigures
{
    public const string Usage = "Usage", Temperature = "Temperature", Vram = "VRAM", Speed = "Speed", Space = "Space", Activity = "Activity";
    public static bool Has(CompactMonitorItems item) => item is CompactMonitorItems.Cpu or CompactMonitorItems.Gpu or CompactMonitorItems.Storage;

    // Without a choice: the drives' rates, the others' share in use.
    public static IReadOnlyList<string> Of(CompactReading reading) => reading.Figures is { Count: > 0 } figures ? figures : Default(reading.Item);
    public static IReadOnlyList<string> Default(CompactMonitorItems item) => item == CompactMonitorItems.Storage ? [Speed] : [Usage];
    public static bool Shows(CompactReading reading, string figure) => Of(reading).Contains(figure);

    // The figures a reading offers, in their order: the graphics adapter's memory sits between the share and the temperature; the
    // drives' rates come first, then the space, the busy share and the temperature.
    public static IReadOnlyList<string> Offered(CompactMonitorItems item) => item switch
    {
        CompactMonitorItems.Gpu => [Usage, Vram, Temperature],
        CompactMonitorItems.Storage => [Speed, Space, Activity, Temperature],
        _ => [Usage, Temperature]
    };

    // How many values the figures chosen show: the rates are two.
    public static int Values(IReadOnlyList<string> figures) => figures.Count + (figures.Contains(Speed) ? 1 : 0);

    // A choice in its order (the share, the memory, then the temperature), each once; an empty or unknown one, and a figure the reading
    // does not offer, is dropped, and no choice left is the default (null).
    public static List<string>? Normalize(CompactMonitorItems item, IEnumerable<string?>? figures)
    {
        if (!Has(item) || figures is null) return null;
        // A pre-gauge drive row called the occupied-space percentage "Usage".
        if (item == CompactMonitorItems.Storage)
            figures = figures.Select(f => string.Equals(f?.Trim(), Usage, StringComparison.OrdinalIgnoreCase) ? Space : f);
        var kept = Offered(item).Where(figure => figures.Any(chosen => string.Equals(chosen?.Trim(), figure, StringComparison.OrdinalIgnoreCase))).ToList();
        return kept.Count > 0 ? kept : null;
    }

    // The share of the graphics adapter's dedicated memory in use in this snapshot and its level; null while it has no reading (an
    // adapter without a memory of its own, a driver that reports none, one asleep).
    public static (double Share, MemoryLevel Level)? Memory(CompactMonitorItems item, MonitorSnapshot? snapshot) =>
        item == CompactMonitorItems.Gpu && snapshot?.Gpu.OrDefault is { NoReadings: false } gpu && gpu.DedicatedFraction is { } share ? (share, ReadingLevels.OfShare(share)) : null;

    // Whether the graphics adapter is known to have no memory share to show: it has no dedicated memory size (an adapter without
    // memory of its own, one Windows gives no size for). The size stays while the adapter sleeps, so a share missing for a moment
    // is not this; the temperature sensor plays no part.
    public static bool MemoryMissing(MonitorSnapshot? snapshot) => snapshot?.Gpu.OrDefault is { DedicatedTotal: null or 0 };

    // A ring's temperature in this snapshot and its level; null while it has none.
    public static (double Celsius, MemoryLevel Level)? Heat(CompactMonitorItems item, MonitorSnapshot? snapshot) => item switch
    {
        CompactMonitorItems.Cpu when snapshot?.Cpu.OrDefault?.Temperature is { } cpu => (cpu, Temperatures.OfCpu(cpu)),
        CompactMonitorItems.Gpu when snapshot?.Gpu.OrDefault?.Temperature is { } gpu => (gpu, Temperatures.OfGpu(gpu)),
        _ => null
    };
}

// The traffic over the period chosen (TrafficPeriods) the collapsed row's DownloadTotal and UploadTotal show.
public static class CompactTraffic
{
    public static bool Estimated(CompactMonitorItems item, MonitorSnapshot? snapshot) => item switch
    {
        CompactMonitorItems.DownloadTotal => snapshot?.Network.OrDefault?.DownEstimateBytes > 0,
        CompactMonitorItems.UploadTotal => snapshot?.Network.OrDefault?.UpEstimateBytes > 0,
        _ => false
    };

    // The traffic in this snapshot; null while the network has no reading, or the total is unavailable.
    public static double? Of(CompactMonitorItems item, MonitorSnapshot? snapshot) => item switch
    {
        CompactMonitorItems.DownloadTotal => snapshot?.Network.OrDefault?.DownTotalBytes,
        CompactMonitorItems.UploadTotal => snapshot?.Network.OrDefault?.UpTotalBytes,
        _ => null
    };
}

// Whether the collapsed frame rate shows the icon of the program it counts in place of the screen glyph (CompactReading.Figures of
// the frame rate: the icon, or an empty choice for the glyph). Without a choice, the icon. The desktop and a program without an
// icon show the glyph. Its name shows on the page only: a name of any length in the row would need a room of fixed width, and leave
// a gap after a short one.
public static class CompactFrames
{
    public const string Icon = "Icon";
    public static IReadOnlyList<string> Of(CompactReading reading) => reading.Figures ?? [Icon];
    public static bool Shows(CompactReading reading, string part) => Of(reading).Contains(part);

    // The icon or nothing; null stays the default, and an empty choice stays empty.
    public static List<string>? Normalize(IEnumerable<string?>? parts) =>
        parts is null ? null : [.. new[] { Icon }.Where(part => parts.Any(chosen => string.Equals(chosen?.Trim(), part, StringComparison.OrdinalIgnoreCase)))];
}

// The drive letters the collapsed row's drive reading shows (CompactReading.Sources): a box each with the letter inside, its
// outline tracing the volume's space in use or its physical drive's busy share (DriveGauge); the letters of one physical drive
// side by side, then, as chosen (CompactFigures), that drive's read and write rates once, the boxes' shares as figures and the
// drive's temperature once.
public static class CompactSources
{
    // Without a choice, the volume holding Windows.
    public static IReadOnlyList<string> Default => [Storage.WindowsLetter?.ToUpperInvariant() ?? "C:"];
    public static IReadOnlyList<string> Of(CompactReading reading) => reading.Sources is { Count: > 0 } sources ? sources : Default;

    // A choice in letter order, each once; anything but a letter is dropped, and an empty choice is the default (null).
    public static List<string>? Normalize(CompactMonitorItems item, IEnumerable<string?>? sources)
    {
        if (item != CompactMonitorItems.Storage || sources is null) return null;
        var kept = sources.Select(source => source?.Trim().ToUpperInvariant())
            .Where(text => text is { Length: 2 } && text[0] is >= 'A' and <= 'Z' && text[1] == ':').OfType<string>().Distinct().OrderBy(Rank).ToList();
        return kept.Count > 0 ? kept : null;
    }
    public static int Rank(string letter) => letter[0];
    // The letter before a volume's figures when the reading shows more than one: "D".
    public static string Tag(string letter) => letter[..1];

    // A volume's share in use (or free, DeckSettings.MonitorShowFree) and its level, which follows the share in use either way; null
    // while there is none.
    public static (double Share, MemoryLevel Level)? Share(string letter, MonitorSnapshot? snapshot, bool free = false) =>
        snapshot is not null && Storage.Find(snapshot.Storage, letter) is { } found
            ? (free ? found.Volume.FreeFraction : found.Volume.UsedFraction, ReadingLevels.OfShare(found.Volume.UsedFraction)) : null;

    // What a letter's box traces (DriveGauge) and its level: the volume's space, or its drive's busy share; null while there is none.
    public static (double Share, MemoryLevel Level)? Gauge(string letter, MonitorSnapshot? snapshot, DriveGauge gauge, bool free = false) =>
        gauge == DriveGauge.Activity
            ? Activity(letter, snapshot) is { } activity ? (activity.Busy, ReadingLevels.OfShare(activity.Busy)) : null
            : Share(letter, snapshot, free);

    // Whether a letter is known to have nothing to show: no drive is listed at all, or, once the drives are read, none holds it (a
    // drive taken out).
    public static bool Missing(string letter, MonitorSnapshot? snapshot, SensorStates states)
    {
        if (states.Storage == SensorState.None) return true;
        return states.Storage == SensorState.Found && snapshot is { Storage.Count: > 0 } && Storage.Find(snapshot.Storage, letter) is null;
    }
    // Whether a letter's box is known to have nothing to trace: the letter is missing, or, for the busy share, the counters are, or
    // its volume has no drive of its own (it spans drives).
    public static bool GaugeMissing(string letter, MonitorSnapshot? snapshot, SensorStates states, DriveGauge gauge)
    {
        if (Missing(letter, snapshot, states)) return true;
        if (gauge == DriveGauge.Space) return false;
        return states.DiskActivity == SensorState.None || snapshot is { Storage.Count: > 0 } && Storage.Find(snapshot.Storage, letter) is { Drive.Number: < 0 };
    }

    // The physical drive holding a letter's volume, by number; null while it is not known, and for a volume spanning drives.
    public static int? DriveOf(string letter, MonitorSnapshot? snapshot) =>
        snapshot is not null && Storage.Find(snapshot.Storage, letter) is { } found && found.Drive.Number >= 0 ? found.Drive.Number : null;

    // The activity of the physical drive holding a letter's volume (its rates and busy share); null while there is none.
    public static DiskActivity? Activity(string letter, MonitorSnapshot? snapshot) =>
        snapshot is not null ? Storage.Find(snapshot.Storage, letter)?.Drive.Activity : null;

    // Whether a letter is known to have no rates of its own to show: the counters are missing, its volume has no drive of its own
    // (it spans drives), or a letter before it among those chosen (letters) lies on the same drive, which shows the drive's rates
    // once, for all its letters.
    public static bool ActivityMissing(string letter, IReadOnlyList<string> letters, MonitorSnapshot? snapshot, SensorStates states)
    {
        if (Missing(letter, snapshot, states) || states.DiskActivity == SensorState.None) return true;
        if (snapshot is not { Storage.Count: > 0 } || Storage.Find(snapshot.Storage, letter) is not { } found) return false;
        if (found.Drive.Number < 0) return true;
        foreach (var earlier in letters)
        {
            if (string.Equals(earlier, letter, StringComparison.OrdinalIgnoreCase)) break;
            if (Storage.Find(snapshot.Storage, earlier)?.Drive.Number == found.Drive.Number) return true;
        }
        return false;
    }

    // The temperature of the physical drive holding a letter's volume and its level (with the drive's own warning and critical
    // temperatures, Temperatures.OfDisk); null while there is none.
    public static (double Celsius, MemoryLevel Level)? Heat(string letter, MonitorSnapshot? snapshot) =>
        snapshot is not null && Storage.Find(snapshot.Storage, letter)?.Drive.Temperature is { } disk ? (disk.Celsius, Temperatures.OfDisk(disk)) : null;

    // Whether a letter is known to have no temperature of its own to show: no drive gives one, its drive is not solid-state (only those
    // are asked) or spans drives, or a letter before it among those chosen (letters) lies on the same drive, which shows the drive's
    // temperature once, for all its letters.
    public static bool HeatMissing(string letter, IReadOnlyList<string> letters, MonitorSnapshot? snapshot, SensorStates states)
    {
        if (Missing(letter, snapshot, states) || states.DiskTemperatures == SensorState.None) return true;
        if (snapshot is not { Storage.Count: > 0 } || Storage.Find(snapshot.Storage, letter) is not { } found) return false;
        if (found.Drive.Number < 0 || !found.Drive.SolidState && found.Drive.Temperature is null) return true;
        foreach (var earlier in letters)
        {
            if (string.Equals(earlier, letter, StringComparison.OrdinalIgnoreCase)) break;
            if (Storage.Find(snapshot.Storage, earlier)?.Drive.Number == found.Drive.Number) return true;
        }
        return false;
    }
}
