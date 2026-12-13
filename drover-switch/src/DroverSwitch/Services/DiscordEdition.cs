using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace DroverSwitch.Services;

/// <summary>Which Discord launcher is in use: Phoenix (Discord 2.x launcher, phoenix-*\Discord.exe, which starts
/// app-*\Discord.exe itself) or Classic (Squirrel Update.exe). For a running Discord this is decided from the
/// processes: a running phoenix-* Discord.exe, or an app-* Discord.exe whose parent lives in phoenix-*.
/// For a closed one, from whether a phoenix-* folder is installed.</summary>
public static class DiscordEdition
{
    public const string Phoenix = "Phoenix";
    public const string Classic = "Classic";

    public static string? Detect(bool running)
    {
        try
        {
            if (running)
            {
                var procs = DiscordLocator.GetRunningDiscordProcesses().ToList();
                try
                {
                    if (procs.Count == 0)
                        return null;
                    DateTime? earliest = null;
                    foreach (var p in procs)
                    {
                        if (IsPhoenixPath(PathOf(p)))
                            return Remember(p, Phoenix);
                        if (Cache.TryGetValue(p.Id, out var c) && StartOf(p) == c.Start)
                            return c.Edition;
                        var parent = ParentPath(p);
                        if (IsPhoenixPath(parent))
                            return Remember(p, Phoenix);
                        if (StartOf(p) is { } st && (earliest is null || st < earliest))
                            earliest = st;
                    }
                    // Phoenix has already exited (it only launches app-*): it writes updater_launcher.log on each
                    // launch, so a log written right around Discord's start means Discord came from Phoenix.
                    var phoenix = earliest is { } s0 && LauncherLogNear(s0);
                    foreach (var p in procs)
                        Remember(p, phoenix ? Phoenix : Classic);
                    return phoenix ? Phoenix : Classic;
                }
                finally
                {
                    foreach (var p in procs) p.Dispose();
                }
            }

            var installed = DiscordLocator.FindDiscordDirs()
                .Select(d => Path.GetDirectoryName(d.TrimEnd('\\', '/')))
                .Where(b => b is not null).Distinct(StringComparer.OrdinalIgnoreCase)
                .Any(b => Directory.GetDirectories(b!, "phoenix-*").Length > 0);
            return installed ? Phoenix : Classic;
        }
        catch
        {
            return null;
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, (DateTime? Start, string Edition)> Cache = new();

    private static string Remember(Process p, string edition)
    {
        Cache[p.Id] = (StartOf(p), edition);
        return edition;
    }

    private static DateTime? StartOf(Process p)
    {
        try { return p.StartTime; }
        catch { return null; }
    }

    private static bool LauncherLogNear(DateTime start)
    {
        foreach (var d in DiscordLocator.FindDiscordDirs())
        {
            var b = Path.GetDirectoryName(d.TrimEnd('\\', '/'));
            if (b is null || Directory.GetDirectories(b, "phoenix-*").Length == 0)
                continue;
            var log = Path.Combine(b, "updater_launcher.log");
            if (!File.Exists(log))
                continue;
            var w = File.GetLastWriteTime(log);
            if (w >= start.AddMinutes(-3) && w <= start.AddMinutes(1))
                return true;
        }
        return false;
    }

    private static bool IsPhoenixPath(string? path) =>
        path is not null && path.Contains(@"\phoenix-", StringComparison.OrdinalIgnoreCase);

    private static string? PathOf(Process p)
    {
        try { return p.MainModule?.FileName; }
        catch { return null; }
    }

    private static string? ParentPath(Process p)
    {
        try
        {
            var pbi = new ProcessBasicInformation();
            if (NtQueryInformationProcess(p.Handle, 0, ref pbi, Marshal.SizeOf(pbi), out _) != 0)
                return null;
            using var parent = Process.GetProcessById((int)pbi.InheritedFromUniqueProcessId);
            // A recycled PID would be younger than its "child".
            if (parent.StartTime > p.StartTime)
                return null;
            return PathOf(parent);
        }
        catch
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr ExitStatus;
        public IntPtr PebBaseAddress;
        public IntPtr AffinityMask;
        public IntPtr BasePriority;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int infoClass, ref ProcessBasicInformation info,
        int size, out int returnLength);
}
