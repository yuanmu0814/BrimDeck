using BrimDeck.Core;

internal static class MonitorProfileTests
{
    internal static void Run(string root, Action<string, bool> check)
    {
        var rates = DiskActivities.FromCounters([("0 C: E:", 10), ("2 F:", 75), ("_Total", 99)],
            [("2 F:", 272), ("0 C: E:", 32)], [("0 C: E:", 10), ("2 F:", 310)]);
        check("Physical disk rates and busy time match by disk number when PDH reorders USB counters",
            rates.Count == 2 && rates[2] == new DiskActivity(.25, 272, 310) && rates[0].ReadBytesPerSecond == 32);
        var gpu = new GpuProcessUsage([(3, 1, 20), (4, 1, 35), (4, 2, 15), (5, 2, 50)]);
        var processes = ProcessSample.Folded([new(3, "A", 1, 1, "a"), new(4, "A", 1, 1, "a"),
            new ProcessSample(5, "B", 30, 2) { GpuPercent = gpu.Of(5) }], ProcessSort.Gpu, gpu);
        check("GPU sorting groups each app by its busiest engine", processes.Count == 2 && processes[0].GpuPercent == 55);
        check("The original fan flag stays distinct from the two new traffic items",
            (int)CompactMonitorItems.Fans == 4096 && (CompactMonitorItems.Fans & CompactMonitor.Traffic) == 0);
        check("Legacy drive percentages retain their temperature and free-space options",
            CompactFigures.Normalize(CompactMonitorItems.Storage, ["Usage", "Temperature"]) is ["Space", "Temperature"]);
        var settings = new DeckSettings { UsbTemperatureServiceEnabled = true, CoreDisplay = CoreDisplay.Matrix, MonitorStorage = true };
        settings.Normalize();
        var tiles = ExpandedGrid.Seed(settings, ["C:", "F:"]);
        check("Grid seeds one tile per configured drive", tiles.Any(x => x.Letter == "F:") && tiles.Any(x => x.Letter == "C:"));
        var source = settings.CurrentProfile;
        var other = Profiles.Duplicate(settings, source, "Secondary");
        settings.Profiles.Add(other);
        settings = Profiles.Switch(settings, other.Id);
        settings.CoreDisplay = CoreDisplay.Columns;
        settings.ExpandedCustomCards = true;
        settings.ExpandedGridTiles = tiles;
        settings = Profiles.Switch(settings, source);
        check("Profiles preserve per-screen layout while sharing the USB service setting",
            settings.CoreDisplay == CoreDisplay.Matrix && Profiles.For(settings, other.Id).CoreDisplay == CoreDisplay.Columns &&
            settings.UsbTemperatureServiceEnabled && !settings.ExpandedCustomCards && Profiles.For(settings, other.Id).ExpandedCustomCards);
        using var buffer = new MemoryStream();
        ConfigBackup.Write(buffer, new(new() { Version = "1.2.5" }, ConfigBackup.SettingsText(settings, "1.2.5"), new Dictionary<string, byte[]>(), null, null));
        buffer.Position = 0;
        var imported = ConfigBackup.Read(buffer, new Version(1, 2, 5));
        check("Backups round trip profiles and grid tiles and exclude keys by default", imported.Keys.Count == 0 &&
            Profiles.For(imported.Settings, other.Id).ExpandedGridTiles?.SequenceEqual(tiles) == true);
        var old = Directory.CreateDirectory(Path.Combine(root, "original")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(root, "moved")).FullName;
        var blocked = Directory.CreateDirectory(Path.Combine(root, "occupied")).FullName;
        File.WriteAllText(Path.Combine(old, "settings.json"), "sample");
        var folder = new LocalDataFolder(old);
        folder.Schedule(target);
        check("The new data folder remains empty until restart", !Directory.EnumerateFileSystemEntries(target).Any());
        var restarted = new LocalDataFolder(old);
        check("Data migrates once and leaves the source available", restarted.Initialize() is null && restarted.Root == target &&
            File.ReadAllText(Path.Combine(target, "settings.json")) == "sample" && File.Exists(Path.Combine(old, "settings.json")));
        restarted.Schedule(blocked);
        File.WriteAllText(Path.Combine(blocked, "settings.json"), "user");
        var retry = new LocalDataFolder(old);
        check("A newly occupied destination cannot replace existing data", retry.Initialize() is not null && retry.Root == target &&
            File.ReadAllText(Path.Combine(blocked, "settings.json")) == "user" && retry.Pending is null);
    }
}
