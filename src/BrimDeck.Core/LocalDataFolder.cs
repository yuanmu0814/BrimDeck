using System.Text.Json;

namespace BrimDeck.Core;

// The pointer lives in the original directory. Defer copying until the next launch owns the
// single-instance mutex, before opening the settings, price cache, log or update service.
public sealed class LocalDataFolder(string original)
{
    public sealed record Location(string? Active = null, string? Pending = null);
    private const string FileName = "data-location.json";
    private readonly string _home = Path.TrimEndingDirectorySeparator(Path.GetFullPath(original));
    private string Pointer => Path.Combine(_home, FileName);
    public static LocalDataFolder Current { get; } = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BrimDeck"));
    public string Root { get; private set; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(original));
    public string? Pending { get; private set; }

    private void Save(Location location)
    {
        Directory.CreateDirectory(_home);
        var temp = Path.Combine(_home, $"{FileName}.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(temp, JsonSerializer.Serialize(location));
        File.Move(temp, Pointer, overwrite: true);
        Pending = location.Pending;
    }

    private static void CheckDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            Path.GetPathRoot(path) == path || !Directory.Exists(path))
            throw new IOException(Loc.T("请选择本机的可用文件夹。", "Choose an available local folder."));
        for (var folder = new DirectoryInfo(path); folder is not null; folder = folder.Parent)
            if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException(Loc.T("数据目录不能经过链接。", "Data folders cannot use links."));
    }

    private string Validate(string destination)
    {
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        CheckDirectory(target);
        foreach (var from in new[] { Root, _home })
        {
            var a = from + Path.DirectorySeparatorChar;
            var b = target + Path.DirectorySeparatorChar;
            if (a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase))
                throw new IOException(Loc.T("新旧数据目录不能相同或相互包含。", "The old and new folders must be separate."));
        }
        if (Directory.EnumerateFileSystemEntries(target).Any())
            throw new IOException(Loc.T("目标文件夹必须为空，已有文件不会被覆盖。", "Choose an empty folder. Existing files will not be overwritten."));
        return target;
    }

    public void Schedule(string? folder) => Save(new(Root == _home ? null : Root, folder is null ? null : Validate(folder)));

    public string? Initialize()
    {
        if (!Directory.Exists(_home)) return null;
        Location location;
        try
        {
            location = JsonSerializer.Deserialize<Location>(File.ReadAllText(Pointer)) ?? throw new InvalidDataException();
        }
        catch (FileNotFoundException) { return null; }
        if (location.Active is { } active)
        {
            CheckDirectory(active);
            if (!File.Exists(Path.Combine(active, ".brimdeck-data")))
                throw new IOException(Loc.T("找不到 BrimDeck 数据目录标记。", "BrimDeck data folder marker is missing."));
            Root = active;
        }
        if (location.Pending is not { } pending) return null;
        Pending = pending;
        try
        {
            var to = Validate(pending);
            Copy(Root, to);
            File.WriteAllText(Path.Combine(to, ".brimdeck-data"), "BrimDeck");
            Save(new(to));
            Root = to;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Schedule(null);
            return Loc.T("迁移未完成，继续使用原目录。", "Migration failed. The previous folder remains active. ") + ex.Message;
        }
    }

    private static void Copy(string from, string to)
    {
        foreach (var item in new DirectoryInfo(from).EnumerateFileSystemInfos())
        {
            if (item.Name is FileName or ".brimdeck-data") continue;
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException(Loc.T("原目录包含链接，已停止迁移。", "The source contains a link. Migration stopped."));
            var target = Path.Combine(to, item.Name);
            if (item is DirectoryInfo)
            {
                Directory.CreateDirectory(target);
                CheckDirectory(target);
                Copy(item.FullName, target);
            }
            else File.Copy(item.FullName, target, overwrite: false);
        }
    }
}
