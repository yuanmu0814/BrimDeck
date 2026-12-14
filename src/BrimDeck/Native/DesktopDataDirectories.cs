using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;

namespace BrimDeck.Native;

// Electron passes the resolved profile to renderers even when the main process got it from
// its own environment. Inspect only the requested product in this Windows session. Cache
// paths, never command lines. A restart invalidates the cache on the next refresh.
internal sealed class DesktopDataDirectories
{
    private readonly ConcurrentDictionary<string, (int[] Pids, string? Folder)> _cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly int Session = CurrentSession();

    private static int CurrentSession()
    {
        using var process = Process.GetCurrentProcess();
        return process.SessionId;
    }

    public string? Find(string application)
    {
        if (application is not ("Cursor" or "Grok Bot")) return null;
        try
        {
            var processes = Process.GetProcessesByName(application);
            int[] pids;
            try { pids = processes.Where(p => p.SessionId == Session).Select(p => p.Id).Order().ToArray(); }
            finally { foreach (var process in processes) process.Dispose(); }
            if (pids.Length == 0) { _cache.TryRemove(application, out _); return null; }
            if (_cache.TryGetValue(application, out var previous) && previous.Pids.SequenceEqual(pids)) return previous.Folder;

            using var query = new ManagementObjectSearcher(
                $"SELECT ProcessId, CommandLine FROM Win32_Process WHERE SessionId={Session} AND Name='{application}.exe'");
            query.Options.Timeout = TimeSpan.FromSeconds(2);
            using var results = query.Get();
            IEnumerable<string> Lines()
            {
                foreach (ManagementObject row in results)
                {
                    using (row)
                        if (row["ProcessId"] is uint pid && pids.Contains((int)pid) && row["CommandLine"] is string line) yield return line;
                }
            }
            var selected = SelectFolder(Lines());
            _cache[application] = (pids, selected);
            return selected;
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException
            or InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException or IOException or TimeoutException)
        { return null; }
    }

    internal static string? SelectFolder(IEnumerable<string> lines)
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var renderers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
            if (Parse(line, out bool renderer) is { } folder) (renderer ? renderers : folders).Add(folder);
        // Never choose an arbitrary account when several profiles are open.
        var candidates = renderers.Count > 0 ? renderers : folders;
        return candidates.Count == 1 ? candidates.Single() : null;
    }

    private static string? Parse(string line, out bool renderer)
    {
        renderer = false;
        if (!line.Contains("--user-data-dir", StringComparison.Ordinal)) return null;
        nint args = CommandLineToArgvW(line, out int count);
        if (args == 0) return null;
        try
        {
            string Arg(int i) => Marshal.PtrToStringUni(Marshal.ReadIntPtr(args, i * IntPtr.Size)) ?? "";
            string? path = null;
            const string option = "--user-data-dir";
            for (int i = 1; i < count; i++)
            {
                string arg = Arg(i);
                if (arg == "--") break;
                if (arg == "--type=renderer") renderer = true;
                else if (arg.StartsWith("--type=", StringComparison.Ordinal)) return null;
                else if (arg == option && i + 1 < count) path = Arg(++i);
                else if (arg.StartsWith(option + "=", StringComparison.Ordinal)) path = arg[(option.Length + 1)..];
            }
            // Relative paths belong to the other process's working directory. Never probe a
            // network share or device path supplied on a command line.
            if (path is not { Length: >= 3 } || !char.IsAsciiLetter(path[0]) || path[1] != ':' || !Path.IsPathFullyQualified(path)) return null;
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        finally { LocalFree(args); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CommandLineToArgvW(string command, out int count);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint memory);
}
