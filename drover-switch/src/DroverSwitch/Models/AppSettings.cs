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
