using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Win32;

namespace DroverSwitch.Services;

/// <summary>
/// X Swift ↔ DroverSwitch через Native Messaging (docs/xswift-link.md, «Native Messaging»).
/// Браузер сам запускает DroverSwitch.exe как хост <see cref="HostName"/> и пускает к нему только расширения
/// из манифеста хоста (X Swift из Chrome Web Store, X Swift для Firefox/Zen и браузеры, которые подключали
/// кнопкой «Подключить»), поэтому подтверждать подключение не нужно. Хост (<see cref="NativeHost"/>) —
/// ретранслятор: передаёт сообщения запущенному DroverSwitch по 127.0.0.1 с одноразовым токеном из nm.json.
/// </summary>
public static class NativeMessaging
{
    public const string HostName = "com.droverswitch.host";
    /// <summary>X Swift в Chrome Web Store.</summary>
    public const string StoreChromeId = "iimmpokfjcfhckdcnplpfklmfmebpfcf";
    /// <summary>X Swift не из магазина (Disk X, GitHub): постоянный ID от ключа разработчика в manifest.json
    /// (xswift tools/devkey/public-key.txt).</summary>
    public const string DevChromeId = "fjbnehiohphbolnpbllejjhmhjmjlpmk";
    /// <summary>X Swift для Firefox / Zen (gecko id).</summary>
    public const string FirefoxId = "x-swift@xswift.ext";

    // Chromium-браузеры читают каждый свой ключ (Opera и Vivaldi — ключ Chrome).
    private static readonly string[] ChromiumRoots =
    {
        @"Software\Google\Chrome", @"Software\Google\Chrome for Testing", @"Software\Chromium", @"Software\Microsoft\Edge",
        @"Software\Yandex\YandexBrowser", @"Software\BraveSoftware\Brave-Browser",
    };
    private const string MozillaRoot = @"Software\Mozilla";

    public static string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DroverSwitch");
    public static string IpcFile => Path.Combine(DataDir, "nm.json");
    private static string ManifestDir => Path.Combine(DataDir, "native-messaging");

    /// <summary>Так браузер запускает хост: Chrome — «chrome-extension://id/ [--parent-window=N]»,
    /// Firefox — «путь\к\манифесту.json x-swift@xswift.ext».</summary>
    public static bool IsHostLaunch(string[] args) =>
        args.Length >= 1 && (args[0].StartsWith("chrome-extension://", StringComparison.Ordinal) ||
                             (args.Length >= 2 && args[0].EndsWith(".json", StringComparison.OrdinalIgnoreCase) && args[1] == FirefoxId));

    /// <summary>Прописывает хост во всех найденных браузерах (идемпотентно, вызывается при каждом запуске).
    /// <paramref name="chromeOrigins"/> — chrome-extension://id подключённых кнопкой X Swift (сборки не из магазина).</summary>
    public static void Register(IEnumerable<string> chromeOrigins)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return;
        Directory.CreateDirectory(ManifestDir);
        var origins = new[] { $"chrome-extension://{StoreChromeId}/", $"chrome-extension://{DevChromeId}/" }
            .Concat(chromeOrigins.Where(o => System.Text.RegularExpressions.Regex.IsMatch(o, @"\Achrome-extension://[a-p]{32}\z")).Select(o => o + "/"))
            .Distinct().ToArray();
        var chromeJson = Path.Combine(ManifestDir, HostName + ".chromium.json");
        var ffJson = Path.Combine(ManifestDir, HostName + ".firefox.json");
        WriteIfChanged(chromeJson, JsonSerializer.Serialize(new
        {
            name = HostName, description = "DroverSwitch for X Swift", path = exe, type = "stdio", allowed_origins = origins,
        }, new JsonSerializerOptions { WriteIndented = true }));
        WriteIfChanged(ffJson, JsonSerializer.Serialize(new
        {
            name = HostName, description = "DroverSwitch for X Swift", path = exe, type = "stdio", allowed_extensions = new[] { FirefoxId },
        }, new JsonSerializerOptions { WriteIndented = true }));

        foreach (var root in ChromiumRoots)
        {
            // ключ браузера появляется при его первом запуске; Chrome прописываем всегда (его ключ читают Opera и Vivaldi)
            if (root != ChromiumRoots[0] && !KeyExists(root)) continue;
            SetDefault(root + @"\NativeMessagingHosts\" + HostName, chromeJson);
        }
        if (KeyExists(MozillaRoot))
            SetDefault(MozillaRoot + @"\NativeMessagingHosts\" + HostName, ffJson);
    }

    public static void Unregister()
    {
        foreach (var root in ChromiumRoots.Append(MozillaRoot))
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(root + @"\NativeMessagingHosts\" + HostName, throwOnMissingSubKey: false); }
            catch { /* нет — и не надо */ }
        }
        try { Directory.Delete(ManifestDir, recursive: true); } catch { /* нет */ }
        DeleteIpc();
    }

    /// <summary>nm.json: порт моста и токен этого запуска — их читает хост. Пишется после старта моста.</summary>
    public static void WriteIpc(int port, string token)
    {
        Directory.CreateDirectory(DataDir);
        var tmp = IpcFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new { port, token, pid = Environment.ProcessId, version = XSwiftLink.Version }));
        File.Move(tmp, IpcFile, overwrite: true);
    }

    public static void DeleteIpc()
    {
        try
        {
            if (!File.Exists(IpcFile)) return;
            using (var doc = JsonDocument.Parse(File.ReadAllText(IpcFile)))
                if (doc.RootElement.TryGetProperty("pid", out var p) && p.GetInt32() != Environment.ProcessId) return; // чужой (новый) запуск
            File.Delete(IpcFile);
        }
        catch { /* нет или битый */ }
    }

    private static bool KeyExists(string path)
    {
        using var k = Registry.CurrentUser.OpenSubKey(path);
        return k is not null;
    }

    private static void SetDefault(string path, string value)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(path);
            if (k.GetValue("") as string != value) k.SetValue("", value);
        }
        catch { /* политика запрещает — останется подключение кнопкой */ }
    }

    private static void WriteIfChanged(string path, string text)
    {
        try { if (File.Exists(path) && File.ReadAllText(path) == text) return; } catch { }
        File.WriteAllText(path, text);
    }
}
