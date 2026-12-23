using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace DroverSwitch.Services;

/// <summary>
/// Region Google Chrome believes it is in ("variations country" in the Local State file). Chrome takes it from
/// its own service request, which goes past any browser-extension proxy, so with a Russian IP the Gemini button
/// never appears even when X Swift sends Gemini through a foreign proxy. We set it to <see cref="Target"/> while
/// Chrome is closed (Chrome rewrites Local State on exit) and put the original value back when turned off.
/// Chrome stores the country together with its version, so after every Chrome update it re-detects the region -
/// <see cref="Maintain"/> re-applies it the next time Chrome is closed.
/// </summary>
public static class ChromeRegion
{
    public const string Target = "us";

    public static bool IsGoogleChrome(string? exe) =>
        exe is not null && exe.EndsWith(@"\Google\Chrome\Application\chrome.exe", StringComparison.OrdinalIgnoreCase);

    private static string LocalStatePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "User Data", "Local State");

    public static string? ChromeExe()
    {
        try
        {
            var found = BrowserLocator.Find().FirstOrDefault(b => IsGoogleChrome(b.ExePath))?.ExePath;
            if (found is not null) return found;
        }
        catch { /* registry unreadable */ }
        foreach (var root in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.LocalApplicationData })
        {
            var p = Path.Combine(Environment.GetFolderPath(root), "Google", "Chrome", "Application", "chrome.exe");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    public static bool IsInstalled => ChromeExe() is not null && File.Exists(LocalStatePath);

    public static bool IsRunning()
    {
        foreach (var p in Process.GetProcessesByName("chrome"))
        {
            try { if (IsGoogleChrome(p.MainModule?.FileName)) return true; }
            catch { return true; } // can't read the path - assume it's Chrome, never edit under a running browser
            finally { p.Dispose(); }
        }
        return false;
    }

    /// <summary>(country, permanent country) from Local State; nulls when the file or keys are missing.</summary>
    public static (string? Country, string? Permanent) Read()
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(LocalStatePath)) is not JsonObject o) return (null, null);
            var c = o["variations_country"]?.GetValue<string>();
            string? perm = null;
            if (o["variations_permanent_consistency_country"] is JsonArray a && a.Count >= 2)
                perm = a[1]?.GetValue<string>();
            return (c, perm);
        }
        catch { return (null, null); }
    }

    public static bool IsApplied()
    {
        var (c, p) = Read();
        return string.Equals(c, Target, StringComparison.OrdinalIgnoreCase) && string.Equals(p, Target, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Writes the country (null = remove the keys, Chrome detects it again). Only while Chrome is closed.
    /// Returns false if Chrome is running or the file can't be written. <paramref name="previous"/> = country before.</summary>
    public static bool Write(string? country, out string? previous)
    {
        previous = null;
        if (IsRunning()) return false;
        var path = LocalStatePath;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject o) return false;
            previous = o["variations_country"]?.GetValue<string>();
            var bak = path + ".droverswitch.bak";
            if (!File.Exists(bak)) File.Copy(path, bak);
            if (country is null)
            {
                o.Remove("variations_country");
                o.Remove("variations_permanent_consistency_country");
            }
            else
            {
                string? version = null;
                if (o["variations_permanent_consistency_country"] is JsonArray a && a.Count >= 1)
                    version = a[0]?.GetValue<string>();
                if (string.IsNullOrEmpty(version) && ChromeExe() is { } exe)
                    version = FileVersionInfo.GetVersionInfo(exe).ProductVersion;
                o["variations_country"] = country;
                o["variations_permanent_consistency_country"] = new JsonArray(version ?? "", country);
            }
            var tmp = path + ".droverswitch.tmp";
            File.WriteAllText(tmp, o.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
            if (IsRunning()) { File.Delete(tmp); return false; } // Chrome started meanwhile
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch { return false; }
    }

    /// <summary>Closes Chrome windows the normal way (as if the user closed them, so the session is kept) and
    /// waits. Never kills: if Chrome keeps running in the background, returns false.</summary>
    public static async Task<bool> CloseAsync(TimeSpan wait)
    {
        foreach (var p in Process.GetProcessesByName("chrome"))
        {
            try { if (p.MainWindowHandle != IntPtr.Zero) p.CloseMainWindow(); }
            catch { /* gone */ }
            finally { p.Dispose(); }
        }
        var until = DateTime.UtcNow + wait;
        while (DateTime.UtcNow < until)
        {
            if (!IsRunning()) { await Task.Delay(1500); return !IsRunning(); }
            await Task.Delay(500);
        }
        return !IsRunning();
    }

    /// <summary>Starts Chrome again with the last session and, optionally, a page.</summary>
    public static void Start(string? url)
    {
        var exe = ChromeExe();
        if (exe is null) return;
        var args = "--restore-last-session" + (url is null ? "" : $" \"{url}\"");
        try { Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false }); }
        catch { /* gone */ }
    }

    /// <summary>Periodic check (background thread): keeps the region while the option is on and puts the original
    /// back after it was turned off. Touches the file only while Chrome is closed. Returns true if settings changed.</summary>
    public static bool Maintain(Models.AppSettings s)
    {
        if (!File.Exists(LocalStatePath) || IsRunning()) return false;
        if (s.ChromeGeminiRegion)
        {
            if (IsApplied()) return false;
            if (Write(Target, out var prev))
            {
                if (!s.ChromeRegionSaved) { s.ChromeRegionOriginal = prev; s.ChromeRegionSaved = true; return true; }
            }
            return false;
        }
        if (!s.ChromeRegionSaved) return false;
        if (Write(s.ChromeRegionOriginal, out _))
        {
            s.ChromeRegionOriginal = null; s.ChromeRegionSaved = false;
            return true;
        }
        return false;
    }
}
