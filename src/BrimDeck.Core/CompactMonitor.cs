using System.Text.Json.Serialization;

namespace BrimDeck.Core;

// The system monitor's choices beyond its colors. All are saved as numbers, so new members go at the end.
// MonitorMain: the gauge the page shows large; the other one shows small beside it, and a click swaps them.
public enum MonitorMain { Cpu, Gpu }
// CompactMonitorMode: what the notch or capsule shows of the system, after ftop's menu bar strip and corner badges.
// Full is every reading as a strip; Brief is three ring gauges; Custom is the readings chosen in CompactMonitorItems.
// Since the table of readings (CompactReading) these are its presets: Full and Brief set which readings show and which rings
// carry their figure, and Custom is any other setting.
public enum CompactMonitorMode { Full, Brief, Custom }
// DriveGauge: what the outline of a drive letter's box in the collapsed row traces (CompactReading.Gauge): the share of the letter's
// space in use (or free, DeckSettings.MonitorShowFree), or the busy share of the physical drive holding it (Windows' active time).
// The page's boxes always trace the busy share, beside a bar of the space.
public enum DriveGauge { Space, Activity }
// CompactSmoothing: how many frames a second the collapsed readings' dials and core columns are drawn while they ease to a new
// reading; Off shows each reading at once. The values are the frames a second. The memory mode chooses it (MemoryPlan.Smoothing).
public enum CompactSmoothing { Off = 0, Ten = 10, Thirty = 30 }

[Flags]
public enum CompactMonitorItems
{
    None = 0, Columns = 1, Cpu = 2, Memory = 4, Gpu = 8, Download = 16, Upload = 32,
    // The usage and rate readings, as the old Full mode showed them. Storage came later and is not among them (CompactMonitor.Every
    // is every reading, as the Full preset shows them). Temperature was a reading of its own before the temperatures
    // joined CPU, GPU and the drives (CompactFigures); never released, it is dropped from saved tables and its number not reused.
    All = Columns | Cpu | Memory | Gpu | Download | Upload,
    Temperature = 64, Storage = 128,
    // Was the lowest battery among the wireless devices; the devices are a part of the row of their own since 1.3.0
    // (CompactPart.Devices), so it is dropped from saved tables and its number not reused.
    Battery = 256,
    // The whole machine's power draw in watts (PowerResolver) and the machine's own battery (BatteryModel): outside the presets like
    // Storage.
    Power = 512, Charge = 1024,
    // The frame rate of the program in front (FrameRates): one figure for every panel. Outside the presets too.
    Frames = 2048,
    // The traffic downloaded and uploaded over the period chosen (TrafficPeriods), from Windows' record: a reading each, beside the
    // rates, with a double arrow. The presets neither show nor hide them (CompactMonitor.Traffic).
    Fans = 4096, DownloadTotal = 8192, UploadTotal = 16384
}

// One reading of the collapsed strip as set in the settings' table; its place there is its place in the strip, left to right.
// ShowValue: a dial (CPU, memory, GPU) shows its percentage after it, or, off, the dial alone with its letter inside, which is
// narrower; the core columns carry no figure and the rates and the temperature are always text, so it means nothing for them.
// The readings take their colors from the color scheme (CompactMonitor.Roles), as the expanded page does, and at the warning
// and critical levels the collapsed readings' level colors (DeckSettings.CompactWarningColor). Color, ExtraColors,
// WarningColor and CriticalColor are the reading's own colors from before the custom scheme: "#RRGGBB" in place of the
// scheme's in the normal state, for the further channels in the normal state (the core columns' slowest kind of core), and at
// the warning and critical levels. They are kept to read older files, which DeckSettings.Normalize moves into the custom
// scheme and the level colors (CompactMonitor.MoveColors), and are not written.
// Figures: what CPU, GPU and the drives show after their glyph, the share in use and the temperature, and for the GPU also its
// memory's share (CompactFigures), and what the
// frame rate shows of its program, its icon or not (CompactFrames); Sources:
// the drive letters the drives show (CompactSources). Both chosen in the table's menus, null for the default. FiguresInLine:
// both figures side by side in the row's type rather than one above the other in two smaller lines. Gauge: what the drives' boxes
// trace (DriveGauge), set on the drives only; a file without it is from before the boxes (SettingsMigrations.DriveBoxes).
// OnlyHighest: the drives show one letter alone, of those chosen the one whose box traces the most (the space in use or the busy
// share), its drive's figures after it.
public sealed class CompactReading
{
    public CompactMonitorItems Item { get; set; }
    public bool Visible { get; set; } = true;
    public bool ShowValue { get; set; } = true;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? Figures { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool FiguresInLine { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? Sources { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DriveGauge? Gauge { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool OnlyHighest { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Color { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string?>? ExtraColors { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? WarningColor { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? CriticalColor { get; set; }
    [JsonIgnore] public bool HasOwnColors => Color is not null || WarningColor is not null || CriticalColor is not null || ExtraColors?.Any(color => color is not null) == true;
    public void ResetColors() { Color = WarningColor = CriticalColor = null; ExtraColors = null; }
    public CompactReading Copy()
    {
        var copy = (CompactReading)MemberwiseClone();
        copy.ExtraColors = ExtraColors?.ToList();
        copy.Figures = Figures?.ToList();
        copy.Sources = Sources?.ToList();
        return copy;
    }
}

// What the collapsed row shows of the system and how it gives way when the row is short: whole readings leave one by one,
// the least telling first, so what stays is never cut through.
public static class CompactMonitor
{
    // Left to right by default; the settings' table can reorder them.
    public static readonly IReadOnlyList<CompactMonitorItems> Order =
        [CompactMonitorItems.Columns, CompactMonitorItems.Cpu, CompactMonitorItems.Memory, CompactMonitorItems.Gpu, CompactMonitorItems.Download, CompactMonitorItems.Upload,
            CompactMonitorItems.Storage, CompactMonitorItems.Power, CompactMonitorItems.Charge, CompactMonitorItems.Frames, CompactMonitorItems.Fans, CompactMonitorItems.DownloadTotal, CompactMonitorItems.UploadTotal];
    public const CompactMonitorItems Every = CompactMonitorItems.All | CompactMonitorItems.Storage | CompactMonitorItems.Power | CompactMonitorItems.Charge | CompactMonitorItems.Frames
        | CompactMonitorItems.Fans | Traffic;
    // The traffic over a period, which the presets leave as it is: Full and Brief neither show nor hide it, and it does not keep a table
    // from matching them.
    public const CompactMonitorItems Traffic = CompactMonitorItems.DownloadTotal | CompactMonitorItems.UploadTotal;
    // When the row is too short, readings leave in this order.
    public static readonly IReadOnlyList<CompactMonitorItems> LeaveOrder =
        [CompactMonitorItems.Frames, CompactMonitorItems.Power, CompactMonitorItems.Storage, CompactMonitorItems.Charge, CompactMonitorItems.Fans, CompactMonitorItems.UploadTotal, CompactMonitorItems.DownloadTotal, CompactMonitorItems.Upload, CompactMonitorItems.Gpu, CompactMonitorItems.Download, CompactMonitorItems.Columns, CompactMonitorItems.Memory, CompactMonitorItems.Cpu];

    // The readings with a figure that can be hidden.
    public const CompactMonitorItems Rings = CompactMonitorItems.Cpu | CompactMonitorItems.Memory | CompactMonitorItems.Gpu;
    public const CompactMonitorItems Dials = Rings | CompactMonitorItems.Fans;
    public static bool HasValueChoice(CompactMonitorItems item) => item is CompactMonitorItems.Cpu or CompactMonitorItems.Memory or CompactMonitorItems.Gpu or CompactMonitorItems.Fans;
    // The colors a reading has in its normal state: the core columns one for the fastest and one for the slowest kind of core,
    // the others one. Every reading has besides the collapsed readings' warning and critical colors (ReadingLevels).
    public static int Channels(CompactMonitorItems item) => Roles.TryGetValue(item, out var roles) ? roles.Length : 1;
    // The color scheme's color of each channel of a reading in its normal state.
    public static readonly IReadOnlyDictionary<CompactMonitorItems, MonitorRole[]> Roles = new Dictionary<CompactMonitorItems, MonitorRole[]>
    {
        [CompactMonitorItems.Columns] = [MonitorRole.Cpu, MonitorRole.Efficiency], [CompactMonitorItems.Cpu] = [MonitorRole.Cpu],
        [CompactMonitorItems.Memory] = [MonitorRole.Memory], [CompactMonitorItems.Gpu] = [MonitorRole.Gpu],
        [CompactMonitorItems.Download] = [MonitorRole.Download], [CompactMonitorItems.Upload] = [MonitorRole.Upload],
        // The traffic takes its rate's color.
        [CompactMonitorItems.DownloadTotal] = [MonitorRole.Download], [CompactMonitorItems.UploadTotal] = [MonitorRole.Upload],
        // The drives take the memory color unless the custom scheme gives them their own, as the page draws its bars. Power and the
        // machine's battery are drawn in the theme's power style (PowerLook, whose curve takes the CPU color) unless the custom scheme
        // gives them their own.
        [CompactMonitorItems.Storage] = [MonitorRole.Storage],
        [CompactMonitorItems.Power] = [MonitorRole.Power], [CompactMonitorItems.Charge] = [MonitorRole.Battery],
        // The frame rate takes the GPU color unless the custom scheme gives it its own.
        [CompactMonitorItems.Frames] = [MonitorRole.Frames], [CompactMonitorItems.Fans] = [MonitorRole.Cpu]
    };
    public static MonitorRole Role(CompactMonitorItems item, int channel = 0) =>
        Roles.TryGetValue(item, out var roles) ? roles[Math.Clamp(channel, 0, roles.Length - 1)] : MonitorRole.Cpu;

    // Settings saved before the custom scheme gave the collapsed readings their own colors; they leave the readings. Normal-state
    // colors become the custom scheme's over the scheme in use, which the readings followed otherwise: the CPU color is the CPU
    // reading's, else the core columns' fastest. Warning and critical colors become the collapsed readings' level colors: the
    // first a reading sets, in the table's order.
    public static void MoveColors(DeckSettings settings)
    {
        var readings = settings.CompactReadings;
        if (!readings.Any(reading => reading.HasOwnColors)) return;
        var moved = settings.MonitorPalette == MonitorPalette.Custom ? settings.MonitorCustomColors.Copy() : new MonitorCustomColors { Base = settings.MonitorPalette };
        CompactReading? Of(CompactMonitorItems item) => readings.FirstOrDefault(reading => reading.Item == item);
        void Take(MonitorRole role, string? color) { if (color is not null) moved.Set(role, color); }
        Take(MonitorRole.Cpu, Of(CompactMonitorItems.Cpu)?.Color ?? Of(CompactMonitorItems.Columns)?.Color);
        Take(MonitorRole.Efficiency, Of(CompactMonitorItems.Columns)?.ExtraColors?.FirstOrDefault());
        Take(MonitorRole.Memory, Of(CompactMonitorItems.Memory)?.Color);
        Take(MonitorRole.Gpu, Of(CompactMonitorItems.Gpu)?.Color);
        Take(MonitorRole.Download, Of(CompactMonitorItems.Download)?.Color);
        Take(MonitorRole.Upload, Of(CompactMonitorItems.Upload)?.Color);
        if (moved.Changed) { settings.MonitorCustomColors = moved; settings.MonitorPalette = MonitorPalette.Custom; }
        settings.CompactWarningColor ??= readings.Select(reading => reading.WarningColor).FirstOrDefault(color => color is not null);
        settings.CompactCriticalColor ??= readings.Select(reading => reading.CriticalColor).FirstOrDefault(color => color is not null);
        foreach (var reading in readings) reading.ResetColors();
    }

    // What an old mode showed (settings saved before the table; see Readings).
    public static CompactMonitorItems Items(CompactMonitorMode mode, CompactMonitorItems custom) => mode switch
    {
        CompactMonitorMode.Full => CompactMonitorItems.All,
        CompactMonitorMode.Brief => CompactMonitorItems.Cpu | CompactMonitorItems.Memory | CompactMonitorItems.Gpu,
        _ => (custom & CompactMonitorItems.All) is var chosen && chosen != CompactMonitorItems.None ? chosen : CompactMonitorItems.Cpu
    };

    // The table for settings saved before it: Full shows every reading with its figure, Brief the three rings alone, Custom the
    // chosen readings with their figures. All in the default order, following the palette.
    public static List<CompactReading> Readings(CompactMonitorMode mode, CompactMonitorItems custom)
    {
        var shown = Items(mode, custom);
        return [.. Order.Select(item => new CompactReading { Item = item, Visible = (shown & item) != 0, ShowValue = mode != CompactMonitorMode.Brief })];
    }

    // Every reading once, in the saved order: unknown and repeated readings are dropped, missing ones join hidden at the end (the
    // traffic over a period under its rate, where the table has it), a color that is not "#RRGGBB" follows the palette, and colors for
    // channels a reading does not have are dropped.
    public static List<CompactReading> Normalize(IEnumerable<CompactReading?>? readings)
    {
        static string? Valid(string? color) => AppPresets.NormalizeColor(color) is { Length: > 0 } valid ? valid : null;
        static List<string?>? Extra(CompactReading reading)
        {
            var extra = Enumerable.Range(0, Channels(reading.Item) - 1).Select(index => Valid(reading.ExtraColors?.ElementAtOrDefault(index))).ToList();
            return extra.Any(color => color is not null) ? extra : null;
        }
        var list = (readings ?? []).OfType<CompactReading>().Where(reading => Order.Contains(reading.Item)).DistinctBy(reading => reading.Item)
            .Select(reading => new CompactReading { Item = reading.Item, Visible = reading.Visible, ShowValue = reading.ShowValue, Color = Valid(reading.Color),
                ExtraColors = Extra(reading), WarningColor = Valid(reading.WarningColor), CriticalColor = Valid(reading.CriticalColor),
                Figures = reading.Item == CompactMonitorItems.Fans ? CompactFans.Normalize(reading.Figures) : reading.Item == CompactMonitorItems.Frames ? CompactFrames.Normalize(reading.Figures) : CompactFigures.Normalize(reading.Item, reading.Figures), FiguresInLine = CompactFigures.Has(reading.Item) && reading.FiguresInLine, Sources = CompactSources.Normalize(reading.Item, reading.Sources),
                Gauge = reading.Gauge is DriveGauge.Space or DriveGauge.Activity ? reading.Gauge : null,
                OnlyHighest = reading.Item == CompactMonitorItems.Storage && reading.OnlyHighest }).ToList();
        list.AddRange(Order.OrderBy(item => (item & Traffic) != 0).Where(item => list.All(reading => reading.Item != item)).Select(item => new CompactReading { Item = item, Visible = false }));
        // The drives always say what their boxes trace, so a saved file tells itself from one written before the boxes.
        foreach (var reading in list) reading.Gauge = reading.Item == CompactMonitorItems.Storage ? reading.Gauge ?? DriveGauge.Space : null;
        return list;
    }

    public static CompactMonitorItems Visible(IEnumerable<CompactReading> readings) =>
        readings.Where(reading => reading.Visible).Aggregate(CompactMonitorItems.None, (items, reading) => items | reading.Item) & Every;
    // The rings set to show their figure, shown or not.
    public static CompactMonitorItems Values(IEnumerable<CompactReading> readings) =>
        readings.Where(reading => reading.ShowValue).Aggregate(CompactMonitorItems.None, (items, reading) => items | reading.Item) & Dials;
    // What the strip shows: with every reading switched off, CPU, as the old Custom choice did.
    public static CompactMonitorItems Shown(IEnumerable<CompactReading> readings) => Visible(readings) is var shown && shown != CompactMonitorItems.None ? shown : CompactMonitorItems.Cpu;

    // The preset the table matches exactly: Full is every reading with every figure (the rings' figures, the share and the
    // temperature of CPU and GPU, the drives' rates, the frame rate's program icon; not the graphics memory, which is chosen on
    // its own), Brief the three rings alone; else none, and the table itself is the custom choice (saved as Custom in the old key).
    public static CompactMonitorMode? Preset(IEnumerable<CompactReading> readings)
    {
        var all = readings.ToList();
        var (shown, values) = (Visible(all) & ~Traffic, Values(all));
        bool figures = all.All(reading => (!CompactFigures.Has(reading.Item) || CompactFigures.Of(reading).SequenceEqual(FullFigures(reading.Item)))
            && (reading.Item != CompactMonitorItems.Frames || CompactFrames.Shows(reading, CompactFrames.Icon))
            && (reading.Item != CompactMonitorItems.Storage || reading.ShowValue));
        return shown == (Every & ~Traffic) && values == Dials && figures ? CompactMonitorMode.Full
            : shown == Rings && values == CompactMonitorItems.None ? CompactMonitorMode.Brief : null;
    }
    private static string[] FullFigures(CompactMonitorItems item) => item == CompactMonitorItems.Storage
        ? [CompactFigures.Speed] : [CompactFigures.Usage, CompactFigures.Temperature];

    // Sets which readings show and which figures they carry as the preset has them: Full shows every reading with every figure,
    // Brief the three rings without figures; the order, the colors and the drive letters stay. Custom (no preset) changes nothing.
    public static void Apply(IEnumerable<CompactReading> readings, CompactMonitorMode preset)
    {
        if (preset == CompactMonitorMode.Custom) return;
        bool full = preset == CompactMonitorMode.Full;
        foreach (var reading in readings)
        {
            if ((reading.Item & Traffic) != 0) continue;
            bool ring = HasValueChoice(reading.Item);
            reading.Visible = full || (reading.Item & Rings) != 0;
            if (ring) reading.ShowValue = full;
            if (!full) continue;
            if (reading.Item == CompactMonitorItems.Storage) reading.ShowValue = true;
            if (CompactFigures.Has(reading.Item)) reading.Figures = [.. FullFigures(reading.Item)];
            if (reading.Item == CompactMonitorItems.Frames) reading.Figures = null;
        }
    }

    // The width of each reading: a ring with its figure (the ring and the room after it) or alone, the core columns, a rate, the
    // drives, power, the machine's battery, the frame rate, the traffic over a period. figure: the room after a ring, by ring (a ring
    // showing its temperature too takes more).
    public static Func<CompactMonitorItems, double> Widths(CompactMonitorItems values, double ring, Func<CompactMonitorItems, double> figure, double bareRing, double columns, double rate, double storage = 0, double power = 0, double charge = 0, double frames = 0, double traffic = 0) => item => item switch
    {
        CompactMonitorItems.Columns => columns,
        CompactMonitorItems.Cpu or CompactMonitorItems.Memory or CompactMonitorItems.Gpu or CompactMonitorItems.Fans => (values & item) != 0 ? ring + figure(item) : bareRing,
        CompactMonitorItems.Download or CompactMonitorItems.Upload => rate,
        CompactMonitorItems.Storage => storage,
        CompactMonitorItems.Power => power,
        CompactMonitorItems.Charge => charge,
        CompactMonitorItems.Frames => frames,
        CompactMonitorItems.DownloadTotal or CompactMonitorItems.UploadTotal => traffic,
        _ => 0
    };
    // Rings alone, as Brief showed them, sit closer together.
    public static bool RingsOnly(CompactMonitorItems shown, CompactMonitorItems values) => shown != CompactMonitorItems.None && (shown & ~Dials) == 0 && (shown & values) == 0;

    // The shown readings left to right in the order given, each with its left edge from the start of the strip. Each takes its
    // width and the gap after it in proportion to how present it is (1 when settled), so the row closes up smoothly as one
    // leaves; Total is the width they take together.
    public static (List<(CompactMonitorItems Item, double X, double Width, double Presence)> Items, double Total) Arrange(IEnumerable<CompactMonitorItems> order,
        CompactMonitorItems shown, Func<CompactMonitorItems, double> width, double gap, Func<CompactMonitorItems, double> presence)
    {
        var items = new List<(CompactMonitorItems, double, double, double)>();
        return (items, Arrange([.. order.Distinct()], shown, width, gap, presence, items));
    }

    // The same into a list the caller keeps (cleared first), returning Total: the strip arranges its readings on every redraw,
    // and allocates nothing for it. The order must name each item once.
    public static double Arrange(IReadOnlyList<CompactMonitorItems> order, CompactMonitorItems shown, Func<CompactMonitorItems, double> width, double gap,
        Func<CompactMonitorItems, double> presence, List<(CompactMonitorItems Item, double X, double Width, double Presence)> items)
    {
        items.Clear();
        double x = 0, last = 0;
        for (int i = 0; i < order.Count; i++)
        {
            var item = order[i];
            if ((shown & item) == 0 || !Order.Contains(item)) continue;
            double p = Math.Clamp(presence(item), 0, 1), w = Math.Max(0, width(item));
            if (p <= 0) continue;
            items.Add((item, x, w, p));
            x += (w + gap) * p; last = p;
        }
        return Math.Max(0, x - gap * last);
    }

    // The core columns at the strip's scale: each column's width, the gap between them and the width they take, which the strip
    // both measures and draws, so no column falls outside the room it was given. Few cores take 2 apart by 1 each; more share 56,
    // the gap narrowing to half a unit before a column gets narrower than 1; more than fit even then keep columns of 1 and widen
    // the reading, so every core shows.
    public static (double Column, double Gap, double Width) CoreColumns(int cores, double scale)
    {
        cores = Math.Max(1, cores);
        double gap = Math.Max(.5, scale), column = Math.Max(1.5, 2 * scale), room = Math.Round(ColumnsRoom * scale);
        if (cores * column + (cores - 1) * gap <= room) return (column, gap, cores * column + (cores - 1) * gap);
        if ((room - (cores - 1) * gap) / cores is var shared and >= 1) return (shared, gap, room);
        gap = .5;
        if ((room - (cores - 1) * gap) / cores is var narrow and >= 1) return (narrow, gap, room);
        return (1, gap, cores + (cores - 1) * gap);
    }

    // The room the core columns share at scale 1 (width) and their height.
    public const double ColumnsRoom = 56, ColumnsHeight = 14;

    // Whether the columns still fit the room at their narrowest (CoreColumns): beyond that they would widen the reading.
    public static bool CoreColumnsFit(int cores, double scale) => CoreColumns(cores, scale) is var (_, _, width) && width <= Math.Round(ColumnsRoom * scale) + 1e-9;

    // Whether the strip draws the cores as a dot matrix: always or never as chosen; with Auto, once the columns no longer fit.
    public static bool UsesMatrix(CoreDisplay display, int cores, double scale) => display == CoreDisplay.Matrix || display == CoreDisplay.Auto && !CoreColumnsFit(cores, scale);

    // The width the core readout takes: the columns', or the matrix's.
    public static double CoreWidth(CoreDisplay display, int cores, double scale, double dpi, int matrixColumns = 0)
        => UsesMatrix(display, cores, scale) ? CoreMatrix.Strip(cores, scale, dpi, matrixColumns).Width : CoreColumns(cores, scale).Width;

    // The width of the items side by side with this gap between them.
    public static double Width(CompactMonitorItems items, Func<CompactMonitorItems, double> width, double gap)
    {
        double total = 0; int count = 0;
        // By index: asked on every reading of a scrolling strip, and an interface's enumerator would be allocated each time.
        for (int i = 0; i < Order.Count; i++)
        {
            var item = Order[i];
            if ((items & item) == 0) continue;
            total += Math.Max(0, width(item)); count++;
        }
        return count == 0 ? 0 : total + (count - 1) * Math.Max(0, gap);
    }

    // The items that fit in the space, dropping whole readings in LeaveOrder; None when not even one fits.
    public static CompactMonitorItems Fit(CompactMonitorItems items, Func<CompactMonitorItems, double> width, double gap, double available)
    {
        if (!double.IsFinite(available) || available <= 0) return CompactMonitorItems.None;
        var shown = items & Every;
        foreach (var item in LeaveOrder)
        {
            if (Width(shown, width, gap) <= available + 1e-9) return shown;
            shown &= ~item;
        }
        return Width(shown, width, gap) <= available + 1e-9 ? shown : CompactMonitorItems.None;
    }

}

// The colors of the collapsed readings at each level (ReadingLevels), from the color scheme. The normal state has a color per
// channel (CompactMonitor.Roles: the core columns one for the fastest and one for the slowest kind of core); the warning and
// critical states the collapsed readings' warning and critical colors.
public sealed class StripColors(MonitorColors palette)
{
    public MonitorColors Palette { get; } = palette;

    public string Normal(CompactMonitorItems item, int channel = 0) => Palette[CompactMonitor.Role(item, channel)];
    public string At(CompactMonitorItems item, MemoryLevel level, int channel = 0) => Palette.Level(level, Normal(item, channel));
    public string Memory(MemoryLevel level) => At(CompactMonitorItems.Memory, level);

    // A core column's color: in the normal state the kinds of core run from the CPU color, for the fastest kind, to the
    // efficiency color in even steps; at the warning and critical levels the scheme's color for that level.
    public string Core(int group, int groups, MemoryLevel level = MemoryLevel.Normal) => Palette.Level(level, Palette.Core(group, groups));
}

// Widths on whole device pixels, for a DIP width and the device pixels per DIP (1.5 at 150 %). The collapsed row rounds its
// regions down (Down); the readings ask for their width rounded up (Up), so that rounding never takes a reading away.
public static class DevicePixels
{
    public static double Down(double value, double dpi) => double.IsFinite(value) && value > 0 && dpi > 0 ? Math.Floor(value * dpi + .001) / dpi : 0;
    public static double Up(double value, double dpi) => !double.IsFinite(value) || value <= 0 ? 0 : double.IsFinite(dpi) && dpi > 0 ? Math.Ceiling(value * dpi - .001) / dpi : value;
}
