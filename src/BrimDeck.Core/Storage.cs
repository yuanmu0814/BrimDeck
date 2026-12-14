using System.Globalization;

namespace BrimDeck.Core;

// A volume with a drive letter: its letter ("C:"), its label and its size and free space in bytes, as the file system reports
// them for the current user.
public sealed record StorageVolume(string Letter, string Label, ulong Total, ulong Free)
{
    public bool Removable { get; init; }
    public ulong Used => Total - Math.Min(Free, Total);
    public double UsedFraction => Total > 0 ? Math.Clamp((double)Used / Total, 0, 1) : 0;
    public double FreeFraction => Total > 0 ? 1 - UsedFraction : 0;
}

// How busy a physical drive was over the last reading, from Windows' PhysicalDisk counters: Busy, the share of the time it was
// working on requests (100 % less its idle time, Task Manager's active time), and the bytes read and written per second.
public sealed record DiskActivity(double Busy, double ReadBytesPerSecond, double WriteBytesPerSecond);

// A physical drive and its lettered volumes, in letter order. Number is the drive's number (\\.\PhysicalDriveN), or -1 for a volume
// that spans drives or whose drive is unknown; Model is the drive's model. The temperature belongs to the drive, not to a volume.
// SolidState: a solid-state drive, the only kind asked for a temperature. Activity: the drive's work over the last reading, while
// it is read (DiskActivities); none for a volume without a drive of its own.
public sealed record StorageDrive(int Number, string Model, IReadOnlyList<StorageVolume> Volumes)
{
    public bool External { get; init; }
    public DiskTemperature? Temperature { get; init; }
    public bool SolidState { get; init; }
    public DiskActivity? Activity { get; init; }
    public ulong Total => Volumes.Aggregate(0UL, (sum, volume) => sum + volume.Total);
    public ulong Used => Volumes.Aggregate(0UL, (sum, volume) => sum + volume.Used);
    public double UsedFraction => Total > 0 ? Math.Clamp((double)Used / Total, 0, 1) : 0;
    // "C:", or "C: D:" for a drive split into volumes.
    public string Letters => string.Join(" ", Volumes.Select(volume => volume.Letter));
}

// What Windows says of a physical drive: its model, its bus (STORAGE_BUS_TYPE) and whether its media is removable.
public sealed record StorageDisk(string Model, int Bus, bool Removable);

// One entry of the page's storage block: a physical drive with its letters ("C: D:") and its activity, or (Others) the drives that
// did not fit, together, the busiest one's share and their rates summed. Drives: the physical drives it stands for; its space is
// theirs summed. The level follows the share of the space in use.
public sealed record StorageRow(string Label, DiskActivity? Activity, IReadOnlyList<StorageDrive> Drives, bool Others)
{
    // A grouped row keeps the most urgent temperature and never reports a missing sensor as zero.
    public DiskTemperature? Temperature => Drives.Select(d => d.Temperature).OfType<DiskTemperature>()
        .OrderByDescending(t => Temperatures.OfDisk(t)).ThenByDescending(t => t.Celsius).FirstOrDefault();
    public double? Celsius => Temperature?.Celsius;
    public MemoryLevel TemperatureLevel => Temperature is { } heat ? Temperatures.OfDisk(heat) : MemoryLevel.Normal;
    public ulong Total => Drives.Aggregate(0UL, (sum, drive) => sum + drive.Total);
    public ulong Used => Drives.Aggregate(0UL, (sum, drive) => sum + drive.Used);
    public double UsedFraction => Total > 0 ? Math.Clamp((double)Used / Total, 0, 1) : 0;
    // The share shown: of the space in use, or of the space free (DeckSettings.MonitorShowFree).
    public double ShownFraction(bool free) => Total > 0 ? free ? 1 - UsedFraction : UsedFraction : 0;
    public MemoryLevel Level => Total > 0 ? ReadingLevels.OfShare(UsedFraction) : MemoryLevel.Normal;
}

// The drives' activity from Windows' PhysicalDisk counters, whose instances are named by the drive's number and its letters
// ("0 C: D:", "1", "_Total"). The idle time is a percentage that a drive with several queues (NVMe) can report above 100; it is
// taken as 100, so such a drive reads as idle rather than below nothing.
public static class DiskActivities
{
    public const string IdlePath = @"\PhysicalDisk(*)\% Idle Time", ReadPath = @"\PhysicalDisk(*)\Disk Read Bytes/sec", WritePath = @"\PhysicalDisk(*)\Disk Write Bytes/sec";

    // The drive's number at the start of an instance's name; null for the total and for a name without one.
    public static int? Number(string instance)
    {
        int end = 0;
        while (end < instance.Length && char.IsAsciiDigit(instance[end])) end++;
        return end > 0 && (end == instance.Length || instance[end] == ' ') && int.TryParse(instance.AsSpan(0, end), NumberStyles.None, CultureInfo.InvariantCulture, out int number) ? number : null;
    }

    // Each drive with an idle time in this reading, by number; a rate missing for it is none. Empty before the counters' second
    // collection (a rate needs two).
    public static Dictionary<int, DiskActivity> FromCounters(IReadOnlyList<(string Instance, double Value)> idle,
        IReadOnlyList<(string Instance, double Value)> read, IReadOnlyList<(string Instance, double Value)> write)
    {
        // One PhysicalDisk collection normally lists the same instances in the same order on all three counters.
        // Read by index in that case, matching by drive number below if any counter omitted or reordered an instance.
        if (idle.Count == read.Count && idle.Count == write.Count)
        {
            var activity = new Dictionary<int, DiskActivity>(idle.Count);
            int i = 0;
            for (; i < idle.Count; i++)
            {
                var (instance, idlePercent) = idle[i];
                var (readInstance, bytesRead) = read[i];
                var (writeInstance, bytesWritten) = write[i];
                if (readInstance != instance || writeInstance != instance
                    || !double.IsFinite(idlePercent) || !double.IsFinite(bytesRead) || !double.IsFinite(bytesWritten)) break;
                if (Number(instance) is { } number)
                    activity[number] = new DiskActivity(1 - Math.Clamp(idlePercent / 100, 0, 1), Math.Max(0, bytesRead), Math.Max(0, bytesWritten));
            }
            if (i == idle.Count) return activity;
        }
        var counters = new Dictionary<int, (double Busy, double Read, double Write)>();
        foreach (var (instance, value) in idle)
            if (Number(instance) is { } number && double.IsFinite(value))
                counters[number] = (1 - Math.Clamp(value / 100, 0, 1), 0, 0);
        void Rates(IReadOnlyList<(string Instance, double Value)> values, bool reading)
        {
            foreach (var (instance, value) in values)
            {
                if (Number(instance) is not { } number || !counters.TryGetValue(number, out var counter) || !double.IsFinite(value)) continue;
                if (reading) counter.Read = Math.Max(0, value); else counter.Write = Math.Max(0, value);
                counters[number] = counter;
            }
        }
        Rates(read, true); Rates(write, false);
        return counters.ToDictionary(item => item.Key, item => new DiskActivity(item.Value.Busy, item.Value.Read, item.Value.Write));
    }

    // The drives with their activity from this reading; a drive without one (no number, or none read) has none.
    public static IReadOnlyList<StorageDrive> With(IReadOnlyList<StorageDrive> drives, IReadOnlyDictionary<int, DiskActivity>? activity)
    {
        StorageDrive[]? updated = null;
        for (int i = 0; i < drives.Count; i++)
        {
            var drive = drives[i];
            var read = activity is not null && drive.Number >= 0 && activity.TryGetValue(drive.Number, out var found) ? found : null;
            if (read == drive.Activity) continue;
            updated ??= drives.ToArray();
            updated[i] = drive with { Activity = read };
        }
        return updated ?? drives;
    }

    // Several drives as one: the busiest one's share, their rates summed; none while none of them has a reading.
    public static DiskActivity? Combined(IEnumerable<StorageDrive> drives)
    {
        DiskActivity? sum = null;
        foreach (var activity in drives.Select(drive => drive.Activity).OfType<DiskActivity>())
            sum = sum is null ? activity : new DiskActivity(Math.Max(sum.Busy, activity.Busy), sum.ReadBytesPerSecond + activity.ReadBytesPerSecond, sum.WriteBytesPerSecond + activity.WriteBytesPerSecond);
        return sum;
    }
}

// Mounted local volumes, including USB disks and removable media, grouped by physical drive. Network, optical and virtual
// adapter drives are left out, as are small internal recovery partitions. Small removable volumes still show their capacity.
public static class Storage
{
    // STORAGE_BUS_TYPE values that are not internal drives.
    public const int BusUsb = 7, BusSd = 12, BusMmc = 13, BusVirtual = 14, BusFileBackedVirtual = 15;
    // A drive behind a RAID controller (Intel Rapid Storage Technology, a vendor's RAID mode).
    public const int BusRaid = 8;
    public const ulong SmallestVolume = 1UL << 30;
    // The letter of the volume holding Windows, "C:".
    public static string? WindowsLetter { get; } = Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\', '/') is { Length: > 0 } root ? root : null;

    // A file-backed virtual disk that is not removable stays: a Dev Drive (Windows 11) is a VHDX the user keeps as a drive of its
    // own, as is a VHD mounted for good. Its space is also part of the drive that holds its file.
    public static bool Internal(StorageDisk disk) => !disk.Removable && disk.Bus is not (BusUsb or BusSd or BusMmc or BusVirtual);
    public static bool External(StorageDisk disk) => disk.Removable || disk.Bus is BusUsb or BusSd or BusMmc;
    public static bool Listed(StorageDisk disk) => Internal(disk) || External(disk) && disk.Bus is not (BusVirtual or BusFileBackedVirtual);

    // A drive behind a RAID controller is never asked for its temperature: the controller's driver answers for it, and Intel Rapid
    // Storage Technology on one laptop never answered at all, which froze the whole machine. Windows' own settings show no
    // temperature for such a drive either. Its space is listed as any other drive's.
    public static bool AsksTemperature(StorageDisk disk) => disk.Bus != BusRaid && (Internal(disk) || disk.Bus == BusUsb);

    // An NVMe drive, whose SMART / health information log is asked when its temperature property gives none.
    public const int BusNvme = 17;

    // The composite temperature of an NVMe drive's SMART / health information log, as the device's protocol-specific property
    // returns it: a STORAGE_PROTOCOL_DATA_DESCRIPTOR (Version and Size both 48, then the STORAGE_PROTOCOL_SPECIFIC_DATA from 8, whose
    // ProtocolDataOffset at 24 and ProtocolDataLength at 28 place the log from 8), the temperature at bytes 1 and 2 of the log, in
    // kelvin, less 273 as Windows' own temperature property gives it. Zero is a drive that reports none; null where the reply is not
    // such a log.
    public static double? HealthLogCelsius(ReadOnlySpan<byte> reply)
    {
        const int Descriptor = 48, SpecificData = 40, Log = 512;
        if (reply.Length < Descriptor || BitConverter.ToInt32(reply) != Descriptor || BitConverter.ToInt32(reply[4..]) != Descriptor) return null;
        int offset = BitConverter.ToInt32(reply[24..]), length = BitConverter.ToInt32(reply[28..]);
        if (offset < SpecificData || length < Log || 8L + offset + Log > reply.Length) return null;
        int kelvin = reply[8 + offset + 1] | reply[8 + offset + 2] << 8;
        return kelvin == 0 ? null : Temperatures.Plausible(kelvin - 273);
    }

    // The drives from the volumes and the physical drive each lies on (null when it spans drives or its drive is unknown), the
    // drives Windows describes, the temperatures by drive number and the solid-state drives' numbers. A volume on a drive that is
    // not eligible is left out, as is a small internal partition; a volume without a known drive is a drive of its own. Drives in the
    // order of their first letter.
    public static List<StorageDrive> Group(IEnumerable<(StorageVolume Volume, int? Disk)> volumes, IReadOnlyDictionary<int, StorageDisk> disks,
        IReadOnlyDictionary<int, DiskTemperature>? temperatures = null, IReadOnlySet<int>? solid = null)
    {
        bool Keep(StorageVolume volume, int? number) => number is not { } value ? volume.Total >= (volume.Removable ? 1UL : SmallestVolume)
            : disks.TryGetValue(value, out var disk) && Listed(disk) && volume.Total >= (External(disk) ? 1UL : SmallestVolume);
        var kept = volumes.Where(item => Keep(item.Volume, item.Disk)).ToList();
        var drives = kept.Where(item => item.Disk is not null).GroupBy(item => item.Disk!.Value)
            .Select(group => new StorageDrive(group.Key, disks[group.Key].Model, group.Select(item => item.Volume).OrderBy(Letter).ToList())
            {
                Temperature = temperatures is not null && temperatures.TryGetValue(group.Key, out var heat) ? heat : null,
                SolidState = !External(disks[group.Key]) && solid?.Contains(group.Key) == true,
                External = External(disks[group.Key])
            })
            .Concat(kept.Where(item => item.Disk is null).Select(item => new StorageDrive(-1, "", [item.Volume]) { External = item.Volume.Removable }))
            .OrderBy(drive => Letter(drive.Volumes[0])).ToList();
        return drives;
        static string Letter(StorageVolume volume) => volume.Letter.ToUpperInvariant();
    }

    // The entries for room places: each physical drive in the order of its first letter, named by its letters ("C: D:"), with its
    // activity, or, with more drives than places, the first room − 1 and a last entry for the others ("+2"), their activity
    // combined (DiskActivities.Combined).
    public static List<StorageRow> Rows(IReadOnlyList<StorageDrive> drives, int room)
    {
        room = Math.Max(1, room);
        var rows = new List<StorageRow>();
        bool fold = drives.Count > room;
        foreach (var drive in fold ? drives.Take(room - 1) : drives) rows.Add(new StorageRow(drive.Letters, drive.Activity, [drive], false));
        if (fold)
        {
            // With a single place it names the first drive and counts the rest: "C: +1".
            string others = "+" + (drives.Count - room + (room == 1 ? 0 : 1)).ToString(CultureInfo.InvariantCulture);
            var rest = drives.Skip(room - 1).ToList();
            rows.Add(new StorageRow(room == 1 ? drives[0].Letters + " " + others : others, DiskActivities.Combined(rest), rest, true));
        }
        return rows;
    }

    // The drive holding the Windows folder (its letter, "C:"), for the collapsed row's reading: its used share. Null without one.
    public static StorageDrive? System(IReadOnlyList<StorageDrive> drives, string? windowsLetter) =>
        drives.FirstOrDefault(drive => windowsLetter is not null && drive.Volumes.Any(volume => volume.Letter.Equals(windowsLetter, StringComparison.OrdinalIgnoreCase)))
        ?? drives.FirstOrDefault();

    // The drive holding the volume with this letter ("D:"), and that volume; null when no listed drive has it.
    public static (StorageDrive Drive, StorageVolume Volume)? Find(IReadOnlyList<StorageDrive> drives, string letter)
    {
        // By index: asked for each chosen letter on every reading of the collapsed row.
        for (int i = 0; i < drives.Count; i++)
        {
            var volumes = drives[i].Volumes;
            for (int j = 0; j < volumes.Count; j++)
                if (volumes[j].Letter.Equals(letter, StringComparison.OrdinalIgnoreCase)) return (drives[i], volumes[j]);
        }
        return null;
    }

    // An entry's figures in one unit chosen by its size: binary gigabytes, whole from 10 GB ("212", "477", "GB"), or terabytes with
    // one decimal from 1000 GB ("0.4", "1.8", "TB").
    public static (string Used, string Total, string Unit) Sizes(ulong used, ulong total)
    {
        double scale = total / 1_073_741_824d >= 999.5 ? 1_099_511_627_776d : 1_073_741_824d;
        string unit = scale > 1_073_741_824d ? "TB" : "GB";
        string Figure(ulong bytes)
        {
            double value = bytes / scale;
            return unit == "TB" || value < 9.95 ? value.ToString("0.0", CultureInfo.InvariantCulture) : ((int)Math.Round(value)).ToString(CultureInfo.InvariantCulture);
        }
        return (Figure(used), Figure(total), unit);
    }
}
