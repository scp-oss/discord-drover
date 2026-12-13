using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DroverSwitch.Services;

/// <summary>
/// Finds every installed Discord variant's live "app-X.Y.Z" folder, the same way drover's own
/// installer does it (installer/Main.pas: FindDiscordBaseDirs / FindDiscordDirs / GetNewestDiscordDir).
/// Kept independent from drover's Delphi code - this only reads the registry and the filesystem.
/// </summary>
public static class DiscordLocator
{
    public const string DllFileName = "version.dll";
    public const string OptionsFileName = "drover.ini";
    public const string PacketFileName = "drover-packet.bin";

    private static readonly string[] AppNames = { "Discord", "DiscordCanary", "DiscordPTB" };

    private static readonly string[] ExeNames =
    {
        "Discord.exe", "DiscordCanary.exe", "DiscordPTB.exe",
    };

    public static bool IsDiscordExecutable(string fileName) =>
        ExeNames.Any(n => string.Equals(n, fileName, StringComparison.OrdinalIgnoreCase));

    /// <summary>Every "...\app-*\" folder that actually contains a Discord executable, across all variants.</summary>
    public static List<string> FindDiscordDirs()
    {
        var result = new List<string>();

        foreach (var baseDir in FindDiscordBaseDirs())
        {
            if (!Directory.Exists(baseDir))
                continue;

            foreach (var subfolder in Directory.GetDirectories(baseDir, "app-*", SearchOption.TopDirectoryOnly))
            {
                var dir = EnsureTrailingSlash(subfolder);
                if (ExeNames.Any(exe => File.Exists(Path.Combine(dir, exe))))
                    result.Add(dir);
            }
        }

        return result;
    }

    /// <summary>Among the found dirs, the ones where drover (version.dll) is actually installed.</summary>
    public static List<string> FindDroverInstalledDirs(IEnumerable<string> dirs) =>
        dirs.Where(d => File.Exists(Path.Combine(d, DllFileName))).ToList();

    public static string? GetExecutableIn(string dir) =>
        ExeNames.Select(exe => Path.Combine(dir, exe)).FirstOrDefault(File.Exists);

    public static bool IsAnyDiscordRunning() =>
        AppNames.Any(name => Process.GetProcessesByName(name).Length > 0);

    /// <summary>How to start Discord the way its own shortcut does: the launcher in the install root
    /// (Phoenix's Discord.exe stub or Squirrel's Update.exe) with --processStart, so Phoenix/Update decide
    /// which app-* to run. Starting app-*\Discord.exe directly bypasses them. Null = no launcher found.</summary>
    public static ProcessStartInfo? LauncherFor(string appExePath)
    {
        try
        {
            var appDir = Path.GetDirectoryName(appExePath);
            var root = appDir is null ? null : Path.GetDirectoryName(appDir);
            if (root is null)
                return null;
            var exeName = Path.GetFileName(appExePath);
            foreach (var launcher in new[] { Path.Combine(root, exeName), Path.Combine(root, "Update.exe") })
                if (File.Exists(launcher))
                    return new ProcessStartInfo(launcher, $"--processStart {exeName}")
                    {
                        UseShellExecute = false,
                        WorkingDirectory = root,
                    };
        }
        catch { /* fall back to the exe itself */ }
        return null;
    }

    private static readonly object LaunchLock = new();
    private static DateTime _lastLaunch = DateTime.MinValue;

    /// <summary>Starts Discord through its launcher (see <see cref="LauncherFor"/>), or the exe itself - but
    /// only when no Discord process is running and nothing was launched in the last 20 s. Several copies
    /// started at once fight over the updater's database and hang on "Checking for updates".</summary>
    public static bool Launch(string appExePath, bool rightAfterKill = false)
    {
        lock (LaunchLock)
        {
            if ((!rightAfterKill && DateTime.UtcNow - _lastLaunch < TimeSpan.FromSeconds(20)) || IsAnyDiscordRunning())
                return false;
            var psi = LauncherFor(appExePath) ?? new ProcessStartInfo(appExePath) { UseShellExecute = true };
            Process.Start(psi);
            _lastLaunch = DateTime.UtcNow;
            return true;
        }
    }

    /// <summary>Kills every Discord process (all editions, the Phoenix launcher included) and waits until
    /// they are gone, up to 10 s. True when none is left.</summary>
    public static bool KillAll()
    {
        for (var i = 0; i < 20; i++)
        {
            var left = GetRunningDiscordProcesses().ToList();
            if (left.Count == 0)
                return true;
            foreach (var p in left)
            {
                try { p.Kill(entireProcessTree: true); } catch { /* already gone / no access */ }
            }
            System.Threading.Thread.Sleep(500);
        }
        return !IsAnyDiscordRunning();
    }

    /// <summary>Chromium caches in %AppData%\discord* - safe to delete while Discord is closed (login and
    /// settings live elsewhere: Local Storage, settings.json).</summary>
    public static List<string> CacheDirs()
    {
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var result = new List<string>();
        foreach (var app in new[] { "discord", "discordptb", "discordcanary" })
            foreach (var sub in new[] { "Cache", "Code Cache", "GPUCache", "DawnCache", "DawnGraphiteCache",
                         "DawnWebGPUCache", @"Service Worker\CacheStorage", @"Service Worker\ScriptCache" })
            {
                var d = Path.Combine(roaming, app, sub);
                if (Directory.Exists(d))
                    result.Add(d);
            }
        return result;
    }

    public static IEnumerable<Process> GetRunningDiscordProcesses() =>
        AppNames.SelectMany(name => Process.GetProcessesByName(name));

    private static List<string> FindDiscordBaseDirs()
    {
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var app in AppNames)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(
                    $@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{app}");
                var installLocation = key?.GetValue("InstallLocation") as string;
                if (!string.IsNullOrWhiteSpace(installLocation))
                {
                    var dir = EnsureTrailingSlash(installLocation);
                    if (Directory.Exists(dir))
                        dirs.Add(dir);
                }
            }
            catch
            {
                // Registry access can fail for all sorts of harmless reasons; just skip this source.
            }
        }

        try
        {
            using var shellKey = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Discord\shell\open\command");
            var command = shellKey?.GetValue(null) as string;
            if (!string.IsNullOrWhiteSpace(command))
            {
                var match = Regex.Match(command, @"\A""(.+\\)app-");
                if (match.Success)
                {
                    var dir = match.Groups[1].Value;
                    if (Directory.Exists(dir))
                        dirs.Add(dir);
                }
            }
        }
        catch
        {
            // ignore
        }

        return dirs.ToList();
    }

    private static string EnsureTrailingSlash(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;
}
