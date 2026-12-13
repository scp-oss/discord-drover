using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace DroverSwitch.Services;

/// <summary>A browser registered with Windows (Clients\StartMenuInternet).</summary>
public sealed record InstalledBrowser(string Name, string ExePath, bool IsGecko, bool IsDefault)
{
    /// <summary>Opens a URL in exactly this browser.</summary>
    public void Open(string url)
    {
        try { Process.Start(new ProcessStartInfo(ExePath, $"\"{url}\"") { UseShellExecute = false }); }
        catch { /* browser gone */ }
    }
}

/// <summary>Finds installed browsers (Edge, Chrome, Brave, Yandex, Firefox, Opera, Vivaldi, …) and the default one.</summary>
public static class BrowserLocator
{
    // Firefox and its forks take extensions from addons.mozilla.org; everything else here is Chromium-based.
    private static readonly string[] GeckoExes = { "firefox", "waterfox", "librewolf", "floorp", "zen", "mercury", "mullvadbrowser" };
    private static readonly string[] Skip = { "iexplore" };

    public static List<InstalledBrowser> Find()
    {
        var found = new Dictionary<string, (string Name, string Exe)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (hive, path) in new[]
        {
            (Registry.CurrentUser, @"SOFTWARE\Clients\StartMenuInternet"),
            (Registry.LocalMachine, @"SOFTWARE\Clients\StartMenuInternet"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Clients\StartMenuInternet"),
        })
        {
            try
            {
                using var root = hive.OpenSubKey(path);
                if (root is null) continue;
                foreach (var sub in root.GetSubKeyNames())
                {
                    using var k = root.OpenSubKey(sub);
                    using var cmd = k?.OpenSubKey(@"shell\open\command");
                    var exe = ExeFromCommand(cmd?.GetValue(null) as string);
                    if (exe is null || !File.Exists(exe)) continue;
                    var stem = Path.GetFileNameWithoutExtension(exe).ToLowerInvariant();
                    if (Skip.Contains(stem) || found.ContainsKey(exe)) continue;
                    var name = (k!.GetValue(null) as string)?.Trim();
                    found[exe] = (string.IsNullOrEmpty(name) ? sub : name!, exe);
                }
            }
            catch { /* unreadable key */ }
        }

        var def = DefaultBrowserExe();
        return found.Values
            .Select(b => new InstalledBrowser(b.Name, b.Exe,
                GeckoExes.Contains(Path.GetFileNameWithoutExtension(b.Exe).ToLowerInvariant()),
                def is not null && string.Equals(def, b.Exe, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(b => b.IsDefault)
            .ThenBy(b => b.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>The user's https handler (UserChoice ProgId → its open command).</summary>
    private static string? DefaultBrowserExe()
    {
        try
        {
            using var uc = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
            var progId = uc?.GetValue("ProgId") as string;
            if (string.IsNullOrEmpty(progId)) return null;
            using var cmd = Registry.ClassesRoot.OpenSubKey($@"{progId}\shell\open\command");
            return ExeFromCommand(cmd?.GetValue(null) as string);
        }
        catch
        {
            return null;
        }
    }

    private static string? ExeFromCommand(string? cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return null;
        cmd = Environment.ExpandEnvironmentVariables(cmd.Trim());
        if (cmd.StartsWith('"'))
        {
            var end = cmd.IndexOf('"', 1);
            return end > 1 ? cmd[1..end] : null;
        }
        var i = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return i > 0 ? cmd[..(i + 4)] : null;
    }

    /// <summary>The exe's own icon, small, for the browser buttons.</summary>
    public static ImageSource? IconOf(string exePath)
    {
        try
        {
            var info = new ShFileInfo();
            if (SHGetFileInfo(exePath, 0, ref info, (uint)Marshal.SizeOf(info), 0x100) == IntPtr.Zero || info.hIcon == IntPtr.Zero)
                return null;
            try
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return src;
            }
            finally { DestroyIcon(info.hIcon); }
        }
        catch
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attrs, ref ShFileInfo info, uint size, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr h);
}
