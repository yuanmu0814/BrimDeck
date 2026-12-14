namespace BrimDeck.Core;

// The system monitor page's readings. The model, the rule that a missing reading is never shown as zero, and the folding
// of an app's processes into one entry follow ftop by Nongfsq (https://github.com/Nongfsq/ftop, MIT License; see
// ThirdPartyNotices.txt), adapted to what Windows reports.

// A reading that is either known or unavailable for a stated reason. The page shows a dash for an unavailable reading,
// with the reason as its tooltip, and never a made-up zero.
public readonly struct Reading<T>
{
    private readonly T _value;
    private readonly string? _reason;
    public bool HasValue { get; }
    public string Reason => HasValue ? "" : _reason ?? "not read yet";
    private Reading(T value, bool known, string? reason) { _value = value; HasValue = known; _reason = reason; }
    public static Reading<T> Of(T value) => new(value, true, null);
    public static Reading<T> Unavailable(string reason) => new(default!, false, reason);
    public bool TryGet(out T value) { value = _value; return HasValue; }
    public T? OrDefault => HasValue ? _value : default;
    public Reading<TResult> Map<TResult>(Func<T, TResult> map) => HasValue ? Reading<TResult>.Of(map(_value)) : Reading<TResult>.Unavailable(Reason);
    public static implicit operator Reading<T>(T value) => Of(value);
}

// What Windows calls a core, from its efficiency class. A processor with one class has Unknown cores.
public enum CoreTier { Performance, Efficiency, Unknown }

// One logical processor. Group 0 holds the fastest kind of core, counting up to the slowest; Number is its 1-based position
// within its group (the physical core's for a named tier, the logical processor's for Unknown), and Thread is its 1-based
// thread on that physical core when a named tier's core has more than one logical processor. Usage is the 0..1 busy share of
// the last interval.
public sealed record CoreSample(int Id, int Group, CoreTier Tier, int Number, double Usage, Reading<double> FrequencyMhz, double? MaxFrequencyMhz, int? Thread = null)
{
    // 0..1 position of the current frequency within the core's range.
    public double? FrequencyFraction => FrequencyMhz.TryGet(out var mhz) && MaxFrequencyMhz is { } top && top > 0 ? Math.Clamp(mhz / top, 0, 1) : null;

    public string Describe()
    {
        string kind = Tier switch
        {
            CoreTier.Performance => Loc.T("性能核", "Performance core"),
            CoreTier.Efficiency => Loc.T("能效核", "Efficiency core"),
            _ => Loc.T("逻辑处理器", "Logical processor")
        };
        string thread = Thread is { } t ? Loc.T($" · 线程 {t}", $" · thread {t}") : "";
        string frequency = FrequencyMhz.TryGet(out var mhz) ? " · " + MonitorFormat.Gigahertz(mhz) + " GHz" : "";
        return $"{kind} {Number}{thread} · {MonitorFormat.Percent(Usage)}%{frequency}";
    }
}

// Where the processor's temperature comes from, the best first: its own sensors through the sensor service (enhanced sensors,
// PawnIO), a monitor already running (HWiNFO's shared memory, LibreHardwareMonitor's WMI), else the ACPI thermal zones, which may
// be the board near the processor.
public enum CpuTemperatureSource { Zone, Processor, HwInfo, LibreHardwareMonitor }

// Temperature is the processor's in degrees Celsius, null where no source gives one; TemperatureZone the ACPI zone it came from
// when it came from one (Temperatures.Cpu).
public sealed record CpuSample(IReadOnlyList<CoreSample> Cores, Reading<double> FrequencyMhz)
{
    public double? Temperature { get; init; }
    public string? TemperatureZone { get; init; }
    // Where the temperature was read (CpuTemperatureSource); with the processor's own sensors, each core's or each CCD's too.
    public CpuTemperatureSource TemperatureSource { get; init; }
    public IReadOnlyList<double> CoreTemperatures { get; init; } = [];
    public bool CoreTemperaturesAreCcds { get; init; }
    // By index, as Average and Max add up: both are read on every redraw of the collapsed readings, which allocate nothing.
    public double Usage
    {
        get
        {
            if (Cores.Count == 0) return 0;
            double sum = 0;
            for (int i = 0; i < Cores.Count; i++) sum += Cores[i].Usage;
            return sum / Cores.Count;
        }
    }
    public int GroupCount
    {
        get
        {
            if (Cores.Count == 0) return 0;
            int most = int.MinValue;
            for (int i = 0; i < Cores.Count; i++) most = Math.Max(most, Cores[i].Group);
            return most + 1;
        }
    }
    // The cores of each group, fastest group first.
    public IReadOnlyList<IReadOnlyList<CoreSample>> Groups =>
        Enumerable.Range(0, GroupCount).Select(group => (IReadOnlyList<CoreSample>)Cores.Where(core => core.Group == group).ToList()).Where(list => list.Count > 0).ToList();
}

// Windows reports no memory pressure level as macOS does; the level is read from the share of physical memory in use and
// from the commit charge, the memory promised to processes, against its limit (physical memory plus the page file).
public enum MemoryLevel { Normal, Elevated, Critical }

// Cached is the system file cache (standby and modified pages): filled, but given to any app that asks, so Task Manager counts
// it as available. The page draws it after the memory in use, lighter.
public sealed record MemorySample(ulong Total, ulong Used, ulong CommitUsed, ulong CommitLimit, ulong Cached = 0)
{
    // The levels' thresholds: the share of physical memory in use, or the commit charge against its limit.
    // Memory in use is read as every share is (ReadingLevels).
    public const double ElevatedUsed = ReadingLevels.ElevatedShare, ElevatedCommit = .8, CriticalUsed = ReadingLevels.CriticalShare, CriticalCommit = .9;
    public double CachedFraction => Total > 0 ? Math.Clamp((double)Math.Min(Cached, Total - Math.Min(Used, Total)) / Total, 0, 1) : 0;
    public double UsedFraction => Total > 0 ? Math.Clamp((double)Used / Total, 0, 1) : 0;
    // The memory available to apps, the file cache with it, as Task Manager's "available".
    public ulong Free => Total - Math.Min(Used, Total);
    public double FreeFraction => Total > 0 ? 1 - UsedFraction : 0;
    // The share shown: in use, or free (DeckSettings.MonitorShowFree).
    public double Shown(bool free) => free ? FreeFraction : UsedFraction;
    public double CommitFraction => CommitLimit > 0 ? Math.Clamp((double)CommitUsed / CommitLimit, 0, 1) : 0;
    public MemoryLevel Level => UsedFraction >= CriticalUsed || CommitFraction >= CriticalCommit ? MemoryLevel.Critical
        : UsedFraction >= ElevatedUsed || CommitFraction >= ElevatedCommit ? MemoryLevel.Elevated : MemoryLevel.Normal;
}

// DownTotalBytes and UpTotalBytes: the traffic over TotalPeriod as Windows records it (TrafficPeriods); null for a sample that carries
// none (the record not read yet for the period chosen, or not readable).
public sealed record NetworkSample(double DownBytesPerSecond, double UpBytesPerSecond)
{
    public double? DownTotalBytes { get; init; }
    public double? UpTotalBytes { get; init; }
    public TrafficPeriod TotalPeriod { get; init; }
}

// The level of each reading of the collapsed strip, by one rule per kind of reading: a share (CPU, GPU, each core column,
// memory in use) against ElevatedShare and CriticalShare, memory also by its commit charge (MemorySample.Level), and a rate
// against fixed rates. A rate has no share: Windows reports an adapter's link speed, but that is the nominal speed of the
// link (a Wi-Fi rate, or 1 Gb/s on a line that delivers far less), so a share of it would hardly ever rise.
public static class ReadingLevels
{
    public const double ElevatedShare = .8, CriticalShare = .92;
    // Bytes per second in decimal units, as the rates are shown (MonitorFormat.Rate): 10 MB/s and 50 MB/s.
    public const double ElevatedRate = 10_000_000, CriticalRate = 50_000_000;

    public static MemoryLevel OfShare(double share) => share >= CriticalShare ? MemoryLevel.Critical : share >= ElevatedShare ? MemoryLevel.Elevated : MemoryLevel.Normal;
    public static MemoryLevel OfRate(double bytesPerSecond) =>
        bytesPerSecond >= CriticalRate ? MemoryLevel.Critical : bytesPerSecond >= ElevatedRate ? MemoryLevel.Elevated : MemoryLevel.Normal;

    // A reading's level as the strip shows it, Normal while it is unavailable. The core columns as a whole take the busiest
    // core's; the strip colors each column by its own core (OfShare).
    public static MemoryLevel Of(CompactMonitorItems item, MonitorSnapshot? snapshot) => item switch
    {
        CompactMonitorItems.Columns => snapshot?.Cpu.OrDefault is { Cores.Count: > 0 } cores ? OfShare(Busiest(cores.Cores)) : MemoryLevel.Normal,
        CompactMonitorItems.Cpu => snapshot?.Cpu.OrDefault is { } cpu ? OfShare(cpu.Usage) : MemoryLevel.Normal,
        CompactMonitorItems.Memory => snapshot?.Memory.OrDefault?.Level ?? MemoryLevel.Normal,
        CompactMonitorItems.Gpu => snapshot?.Gpu.OrDefault is { } gpu ? OfShare(gpu.Usage) : MemoryLevel.Normal,
        CompactMonitorItems.Download => snapshot?.Network.OrDefault is { } down ? OfRate(down.DownBytesPerSecond) : MemoryLevel.Normal,
        CompactMonitorItems.Upload => snapshot?.Network.OrDefault is { } up ? OfRate(up.UpBytesPerSecond) : MemoryLevel.Normal,
        CompactMonitorItems.Storage => snapshot is not null && Core.Storage.System(snapshot.Storage, Core.Storage.WindowsLetter) is { } drive ? OfShare(drive.UsedFraction) : MemoryLevel.Normal,
        _ => MemoryLevel.Normal
    };

    // The busiest core's share, by index: asked on every redraw of the collapsed readings, which allocate nothing for it.
    private static double Busiest(IReadOnlyList<CoreSample> cores)
    {
        // As Enumerable.Max: a share that is not a number is passed over.
        double most = double.NaN;
        for (int i = 0; i < cores.Count; i++) if (double.IsNaN(most) || cores[i].Usage > most) most = cores[i].Usage;
        return most;
    }
}

// One kind of engine of a graphics adapter (3D, Copy, VideoDecode, ...) with the shares of all processes summed, 0..1.
public sealed record GpuEngine(string Kind, double Usage);

// A graphics adapter, read as Task Manager reads it: its busiest engine type, the processes' shares summed. Engines are its kinds
// of engine in a fixed order (GpuEngines.Order); Name and DedicatedTotal come from the adapter's description and are null where the
// system does not give them. Luid names the adapter until the next restart, Key for good (GpuReadings.Keyed); History is its last
// usage readings, oldest first, 0 to 1.
// Usage is the figure shown: the driver's own where it gives one (UsageSource names the driver), else EngineUsage, the busiest engine
// as Windows counts it (Task Manager's figure), which also tells whether the adapter is awake.
public sealed record GpuSample(double Usage, Reading<ulong> DedicatedBytes)
{
    public double EngineUsage { get; init; }
    public string? UsageSource { get; init; }
    // The board power the driver reports where it is read with the usage (AMD and Intel discrete adapters), in watts.
    public double? DriverWatts { get; init; }
    // The temperature the driver reports with the usage, for an adapter whose graphics kernel gives none (GpuTemperatures).
    public double? DriverTemperature { get; init; }
    // PCI vendor id (0x10DE NVIDIA, 0x1002 AMD, 0x8086 Intel) and where the adapter sits on the bus ("1:0.0"), to find it in its driver.
    public uint VendorId { get; init; }
    public string? Location { get; init; }
    // In degrees Celsius as Task Manager reads it; null without a sensor. TemperatureFrom names the adapter it was read from
    // when that is not this one (this adapter has no sensor and another has), and TemperatureKind says its kind ("独显").
    public double? Temperature { get; init; }
    public string? TemperatureFrom { get; init; }
    public string? TemperatureKind { get; init; }
    public IReadOnlyList<GpuEngine> Engines { get; init; } = [];
    public Reading<ulong> SharedBytes { get; init; } = Reading<ulong>.Unavailable("");
    public string? Name { get; init; }
    public ulong? DedicatedTotal { get; init; }
    public ulong Luid { get; init; }
    public string Key { get; init; } = "";
    // The key saved before adapters had a location (GpuAdapter.LegacyKey), to find a choice saved then.
    public string LegacyKey { get; init; } = "";
    public GpuKind Kind { get; init; }
    // A connected adapter without engine readings at the moment (a laptop's discrete GPU asleep, a driver between readings): it
    // stays listed and choosable, and shows "暂无读数" in place of its figures.
    public bool NoReadings { get; init; }
    public IReadOnlyList<double> History { get; init; } = [];
    public double? DedicatedFraction => DedicatedBytes.TryGet(out var used) && DedicatedTotal is { } total && total > 0 ? Math.Clamp((double)used / total, 0, 1) : null;
}

public static class GpuEngines
{
    // The engines worth a column of their own, in the order Task Manager lists them; other kinds follow by name.
    private static readonly string[] Known = ["3D", "Compute", "Copy", "VideoDecode", "VideoEncode", "VideoProcessing"];
    // "Compute_0" and "Compute_1" are one kind; the suffix numbers engines of a kind.
    public static string Kind(string engineType)
    {
        int cut = engineType.LastIndexOf('_');
        return cut > 0 && int.TryParse(engineType.AsSpan(cut + 1), out _) ? engineType[..cut] : engineType;
    }
    public static IReadOnlyList<GpuEngine> Order(IEnumerable<GpuEngine> engines) => engines
        .GroupBy(engine => Kind(engine.Kind), StringComparer.OrdinalIgnoreCase).Select(group => new GpuEngine(group.Key, Math.Clamp(group.Max(e => e.Usage), 0, 1)))
        .OrderBy(engine => Array.FindIndex(Known, known => known.Equals(engine.Kind, StringComparison.OrdinalIgnoreCase)) is var i and >= 0 ? i : Known.Length)
        .ThenBy(engine => engine.Kind, StringComparer.OrdinalIgnoreCase).ToList();
    public static string Label(string kind) => kind switch
    {
        "3D" => "3D", "Compute" => Loc.T("计算", "Compute"), "Copy" => Loc.T("复制", "Copy"), "VideoDecode" => Loc.T("视频解码", "Video decode"),
        "VideoEncode" => Loc.T("视频编码", "Video encode"), "VideoProcessing" => Loc.T("视频处理", "Video processing"), _ => kind
    };
    // Two or three letters under a narrow column.
    public static string Short(string kind) => kind switch
    { "3D" => "3D", "Compute" => "CMP", "Copy" => "CPY", "VideoDecode" => "DEC", "VideoEncode" => "ENC", "VideoProcessing" => "VP", _ => kind.Length <= 3 ? kind : kind[..3].ToUpperInvariant() };
}

// A process folded into an app's entry. CpuPercent is percent of one core, like ProcessSample's; GpuPercent is that process's
// busiest graphics engine, as Task Manager's GPU column, null when it is not read.
public sealed record ProcessMember(string Name, double CpuPercent, ulong MemoryBytes, double? GpuPercent = null);

public enum ProcessSort { Cpu, Memory, Gpu }

// A row of the process list: one process, or an app with its other processes folded in.
// CpuPercent is percent of one core as it is measured (250 is two and a half cores); the page shows it as a share of the
// whole machine (MonitorFormat.ProcessShare), so an app never passes 100 %. MemoryBytes is the private working set, the
// figure Task Manager shows. GpuPercent is the busiest graphics engine for the process (0..100), as Task Manager's GPU
// column, and for an app the busiest engine with all its processes' shares of it summed (GpuProcessUsage); null while the
// engines are not read, which the page shows as "—" (MonitorFormat.ProcessGpu). AppKey identifies the executable an entry folds
// by; null keeps the process on its own.
public sealed record ProcessSample(int Pid, string Name, double CpuPercent, ulong MemoryBytes, string? AppKey = null, string? Path = null)
{
    public double? GpuPercent { get; init; }
    public IReadOnlyList<ProcessMember> Members { get; init; } = [];
    // Stable while the entry stays in the list: the app, or the process.
    public string Id => AppKey ?? "pid " + Pid;

    // The list with every app's processes folded into one entry that carries their sums and the app's name, ranked by sort.
    // Only what is in the list is summed. An app's GPU comes from gpu, per engine (GpuProcessUsage); null without it.
    public static IReadOnlyList<ProcessSample> Folded(IEnumerable<ProcessSample> list, ProcessSort sort, GpuProcessUsage? gpu = null)
        => Rank(Groups(list, gpu), sort);

    public static ProcessList FoldedRanks(IEnumerable<ProcessSample> list, GpuProcessUsage? gpu)
    {
        var groups = Groups(list, gpu);
        return new(Rank(groups, ProcessSort.Cpu), Rank(groups, ProcessSort.Memory), Rank(groups, ProcessSort.Gpu));
    }

    // The app's totals are shared by all three rankings. Its representative and its member order depend on the sort.
    private readonly record struct Group(ProcessSample First, ProcessSample[]? Processes, double Cpu, ulong Memory, double? Gpu);

    private static List<Group> Groups(IEnumerable<ProcessSample> list, GpuProcessUsage? gpu)
    {
        var groups = new List<Group>();
        foreach (var app in list.GroupBy(sample => sample.Id, StringComparer.OrdinalIgnoreCase))
        {
            var first = app.First();
            if (app.Count() == 1) groups.Add(new(first, null, 0, 0, null));
            else groups.Add(new(first, app.ToArray(), app.Sum(p => p.CpuPercent), (ulong)app.Sum(p => (decimal)p.MemoryBytes),
                gpu?.Of(app.Select(p => p.Pid))));
        }
        return groups;
    }

    private static List<ProcessSample> Rank(List<Group> groups, ProcessSort sort)
    {
        int Heavier(ProcessSample first, ProcessSample second) => sort switch
        {
            ProcessSort.Cpu when first.CpuPercent != second.CpuPercent => second.CpuPercent.CompareTo(first.CpuPercent),
            ProcessSort.Gpu when (first.GpuPercent ?? 0) != (second.GpuPercent ?? 0) => (second.GpuPercent ?? 0).CompareTo(first.GpuPercent ?? 0),
            ProcessSort.Memory when first.MemoryBytes != second.MemoryBytes => second.MemoryBytes.CompareTo(first.MemoryBytes),
            ProcessSort.Cpu => second.MemoryBytes.CompareTo(first.MemoryBytes),
            ProcessSort.Gpu => second.CpuPercent.CompareTo(first.CpuPercent),
            _ => second.CpuPercent.CompareTo(first.CpuPercent)
        };
        Comparison<ProcessSample> compare = Heavier;
        var entries = new List<ProcessSample>(groups.Count);
        foreach (var group in groups)
        {
            if (group.Processes is not { } processes) { entries.Add(group.First); continue; }
            // Start each sort in kernel enumeration order so ties keep the same representative as an independent ranking.
            var ranked = (ProcessSample[])processes.Clone();
            Array.Sort(ranked, compare);
            var head = ranked[0];
            entries.Add(head.AppKey is null ? head : head with
            {
                CpuPercent = group.Cpu, MemoryBytes = group.Memory, GpuPercent = group.Gpu,
                Members = Array.ConvertAll(ranked, sample => new ProcessMember(sample.Name, sample.CpuPercent, sample.MemoryBytes, sample.GpuPercent))
            });
        }
        entries.Sort(compare);
        return entries;
    }
}

// Top is ranked by processor use, ByMemory by memory, ByGpu by graphics use, each folded. GpuReadable is false once it is known
// that this machine gives no process's GPU (no performance counters, or no engine counter): the page then leaves the GPU sort
// and figures out and ranks a GPU sort chosen before by processor use (Shown).
public sealed record ProcessList(IReadOnlyList<ProcessSample> Top, IReadOnlyList<ProcessSample> ByMemory, IReadOnlyList<ProcessSample> ByGpu)
{
    public bool GpuReadable { get; init; } = true;

    // The sort the page shows: the chosen one, or processor use for a GPU sort that cannot be read.
    public ProcessSort Shown(ProcessSort sort) => sort == ProcessSort.Gpu && !GpuReadable ? ProcessSort.Cpu : sort;

    public IReadOnlyList<ProcessSample> Ranked(ProcessSort sort) => sort switch
    {
        ProcessSort.Memory => ByMemory,
        ProcessSort.Gpu => ByGpu,
        _ => Top
    };

    // The app as the chosen sort ranks it, so a card keeps that sort's member order; another ranking when it is only listed there.
    public ProcessSample? For(string id, ProcessSort sort)
    {
        if (Ranked(sort).FirstOrDefault(sample => sample.Id == id) is { } ranked) return ranked;
        return (sort == ProcessSort.Cpu ? null : Top.FirstOrDefault(sample => sample.Id == id))
            ?? (sort == ProcessSort.Memory ? null : ByMemory.FirstOrDefault(sample => sample.Id == id))
            ?? (sort == ProcessSort.Gpu ? null : ByGpu.FirstOrDefault(sample => sample.Id == id));
    }
}

// DownHistory and UpHistory are the last network readings, oldest first, bytes per second; empty until there are two.
// CpuHistory and GpuHistory are the last processor and graphics usage readings in the same way, 0 to 1. Gpus is every graphics
// adapter read; Gpu is the one shown (GpuChoice), and GpuHistory its history.
// The frame rate of the program in front (FrameRates): the frames it presented each second, read from Windows' event tracing, and
// its name; a game shows its own rate, above the refresh rate too. Refresh: the refresh rate of the display the program is on, in
// hertz, null where unknown. History: the rates before, oldest first, one per reading, this one last. Path: the program's
// executable, for its icon; null for the desktop, or where it cannot be read.
public sealed record FrameSample(double PerSecond, string Program)
{
    public string? Path { get; init; }
    public double? Refresh { get; init; }
    public IReadOnlyList<double> History { get; init; } = [];
}

public sealed record MonitorSnapshot(DateTimeOffset Time, int LogicalProcessors, Reading<CpuSample> Cpu, Reading<MemorySample> Memory,
    Reading<NetworkSample> Network, Reading<GpuSample> Gpu, Reading<ProcessList> Processes)
{
    public IReadOnlyList<GpuSample> Gpus { get; init; } = [];
    public IReadOnlyList<double> DownHistory { get; init; } = [];
    public IReadOnlyList<double> UpHistory { get; init; } = [];
    public IReadOnlyList<double> CpuHistory { get; init; } = [];
    public IReadOnlyList<double> GpuHistory { get; init; } = [];
    // The internal drives with their lettered volumes (Storage), each with its temperature while drive temperatures are read;
    // empty while storage is not read.
    public IReadOnlyList<StorageDrive> Storage { get; init; } = [];
    // The whole machine's power draw and its own battery, read only while something shows them (SystemSampler.SetExtras); PowerHistory
    // is the last readings in watts, oldest first, and PowerSummary their peak and average (PowerStats).
    public Reading<PowerSample> Power { get; init; } = Reading<PowerSample>.Unavailable(Loc.T("正在读取", "Reading"));
    public Reading<BatterySample> Battery { get; init; } = Reading<BatterySample>.Unavailable(Loc.T("正在读取", "Reading"));
    public IReadOnlyList<double> PowerHistory { get; init; } = [];
    public PowerSummary? PowerSummary { get; init; }
    // The processor's and the graphics' own power over the same readings, for the page's power line when it shows one of them.
    public PowerTrack CpuPower { get; init; } = PowerTrack.None;
    public PowerTrack GpuPower { get; init; } = PowerTrack.None;
    // The frame rate of the program in front, read only while something shows it (SystemSampler.SetExtras).
    public Reading<FrameSample> Frames { get; init; } = Reading<FrameSample>.Unavailable(Loc.T("正在读取", "Reading"));
    public Reading<FanSample> Fans { get; init; } = Reading<FanSample>.Unavailable(Loc.T("正在读取", "Reading"));
    public static MonitorSnapshot Empty(int logicalProcessors, string reason) => new(DateTimeOffset.Now, logicalProcessors,
        Reading<CpuSample>.Unavailable(reason), Reading<MemorySample>.Unavailable(reason), Reading<NetworkSample>.Unavailable(reason),
        Reading<GpuSample>.Unavailable(reason), Reading<ProcessList>.Unavailable(reason));
}

// Seconds: how long the readings behind the peak and the average cover.
public sealed record PowerSummary(double Peak, double Average, int Count, double Seconds = 0);

// Deltas between two cumulative counters. Each returns null when no time passed or a counter went backwards, as after
// sleep or when an interface went away, so a reading is skipped rather than shown wrong.
public static class MonitorMetrics
{
    // Busy share of a processor between two readings of its idle, kernel and user times. Windows counts idle time inside
    // kernel time.
    public static double? Usage((long Idle, long Kernel, long User) previous, (long Idle, long Kernel, long User) current)
    {
        long idle = current.Idle - previous.Idle, total = current.Kernel - previous.Kernel + current.User - previous.User;
        if (idle < 0 || total <= 0 || idle > total * 1.05) return null;
        return Math.Clamp(1 - (double)idle / total, 0, 1);
    }
    // Bytes per second between two cumulative counters.
    public static double? Rate(ulong previous, ulong current, double seconds)
        => seconds > 0 && current >= previous ? (current - previous) / seconds : null;
    // Percent of one core used between two readings of a process's processor time, in 100 ns units.
    public static double? CpuPercent(long previous, long current, double seconds)
        => seconds > 0 && current >= previous ? (current - previous) / (seconds * 10_000_000) * 100 : null;
}

// Each logical processor's busy time by its group and number, as the counter last gave it. The counter now and then leaves a
// processor out of a reading (an entry it marks invalid); that processor keeps its last figure, so the processors keep their
// number and order and no core column drops out for a second. A reading with none at all is given back empty.
public sealed class ProcessorShares
{
    private readonly Dictionary<(int Group, int Number), double> _last = [];

    public IReadOnlyDictionary<(int Group, int Number), double> Fill(IReadOnlyDictionary<(int Group, int Number), double> read)
    {
        if (read.Count == 0) return read;
        foreach (var (key, value) in read) _last[key] = value;
        return _last;
    }
}
