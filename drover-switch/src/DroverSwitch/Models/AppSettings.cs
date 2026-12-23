using System.Collections.Generic;
namespace DroverSwitch.Models;

public class AppSettings
{
    public List<ProxyProfile> Profiles { get; set; } = new();

    public string? ActiveProfileName { get; set; }

    public bool AutoModeEnabled { get; set; }

    public bool StartWithWindows { get; set; }

    public int CheckIntervalSeconds { get; set; } = 20;

    /// <summary>Telegram proxy (MTProto, out through the active proxy) for Telegram Desktop on this PC and phones on the same Wi-Fi.</summary>
    public bool TgWsEnabled { get; set; }

    /// <summary>Port of the local bridge (127.0.0.1) that drover.ini points to for proxies with a login.</summary>
    public int BridgePort { get; set; } = 31128;

    /// <summary>X Swift (our browser extension) block: store links and "передать прокси".</summary>
    public bool XSwiftEnabled { get; set; }

    /// <summary>Browser extensions allowed to talk to the bridge's /xswift/api (Services/XSwiftLink).</summary>
    public List<XSwiftPairing> XSwiftPairings { get; set; } = new();

    /// <summary>Автосинхронизация с X Swift: расширение → «версия» списка профилей, которую оно уже приняло.</summary>
    public Dictionary<string, string> XSwiftSynced { get; set; } = new();

    /// <summary>Gemini in Chrome: keep Google Chrome's region at "us" (Services/ChromeRegion) so the Gemini button
    /// shows up; X Swift carries the Gemini traffic itself.</summary>
    public bool ChromeGeminiRegion { get; set; }

    /// <summary>Chrome's own region before we changed it (null = there was none), restored when turned off.</summary>
    public string? ChromeRegionOriginal { get; set; }

    public bool ChromeRegionSaved { get; set; }

    public int TgWsPort { get; set; } = 1443;

    /// <summary>32 hex chars, generated once on first enable - changing it would break proxies already
    /// added to Telegram on the PC and phones.</summary>
    public string? TgWsSecret { get; set; }

    /// <summary>LAN address picked in the phone QR dialog (PC with several networks); null = automatic.</summary>
    public string? TgWsLanIp { get; set; }

    /// <summary>The firewall UAC prompt was already offered at app start (not repeated on every login).</summary>
    public bool TgWsFirewallAsked { get; set; }


    public static AppSettings CreateDefault() => new()
    {
        Profiles = new List<ProxyProfile>
        {
            new() { Name = "Прямое соединение", ProxyUrl = "" },
        },
    };
}

public class XSwiftPairing
{
    /// <summary>chrome-extension://&lt;id&gt; or moz-extension://&lt;uuid&gt;.</summary>
    public string Origin { get; set; } = "";

    /// <summary>SHA-256 (hex) of the token the extension holds; the token itself is not stored.</summary>
    public string? TokenSha256 { get; set; }

    public System.DateTime Added { get; set; }
}
