using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace DroverSwitch.Services;

/// <summary>
/// Telegram proxy for Telegram Desktop on this PC and phones on the same Wi-Fi: a local MTProto proxy
/// (<see cref="TgMtprotoRelay"/>, inside DroverSwitch itself) that reaches Telegram's data centers through the
/// proxy active in DroverSwitch - the same HTTP proxy Discord goes through. Earlier versions ran
/// Flowseal/tg-ws-proxy with a Cloudflare Worker; links already added in Telegram (port, dd + secret) stay valid.
///
/// It listens on all interfaces, so a phone on the same Wi-Fi can use this PC as its proxy
/// (QR with the LAN address); Telegram Desktop on this PC gets the same LAN address (127.0.0.1 only
/// when the PC has no LAN), so the PC and the phones show one and the same proxy.
/// </summary>
public static class TgWsService
{
    public const int DefaultPort = 1443;

    /// <summary>Folder of the tg-ws-proxy.exe that versions up to 0.2.21 extracted and ran.</summary>
    private static readonly string OldTgWsExe = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DroverSwitch", "tg-ws-proxy", "tg-ws-proxy.exe");

    private static TgMtprotoRelay? _relay;
    private static int _port = DefaultPort;
    private static string _secret = "";
    private static string? _startError;

    public static event Action? StateChanged;

    public static bool IsRunning => _relay is not null;

    /// <summary>Start failure (port busy) or the last failed connection to Telegram through the proxy.</summary>
    public static string? LastError => _startError ?? _relay?.LastError;

    public static string NewSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    /// <summary>tg://socks link: plain SOCKS5 to DroverSwitch (login tg, password = secret) - no extra encryption
    /// on the local hop. The same port still accepts the old tg://proxy (MTProto dd+secret) links.</summary>
    public static string Link(string host, int port, string secret) =>
        $"tg://socks?server={host}&port={port}&user={TgMtprotoRelay.SocksUser}&pass={secret}";

    public static string LocalLink => Link("127.0.0.1", _port, _secret);

    /// <summary>Link for Telegram Desktop on this PC: the LAN address (same as the phone QR), or
    /// 127.0.0.1 when there's no LAN at all.</summary>
    public static string DesktopLink => LanLink ?? LocalLink;

    public static string? LanLink => LanAddress() is { } ip ? Link(ip, _port, _secret) : null;

    public static string LinkFor(string ip) => Link(ip, _port, _secret);

    /// <summary>The address the user picked in the QR dialog (saved in settings); used while that
    /// address still exists on this PC, otherwise the best candidate wins.</summary>
    public static string? PreferredLanIp { get; set; }

    /// <summary>A private IPv4 of this PC that a phone could reach, with a human label for its adapter.</summary>
    public sealed record LanCandidate(string Address, string Adapter, bool IsVirtual)
    {
        public string Display => $"{Address} — {Adapter}" + (IsVirtual ? " (виртуальный)" : "");
    }

    /// <summary>Best LAN address for the phone QR (see <see cref="LanCandidates"/>).</summary>
    public static string? LanAddress()
    {
        var all = LanCandidates();
        if (PreferredLanIp is { } p && all.Any(c => c.Address == p))
            return p;
        return all.FirstOrDefault()?.Address;
    }

    // adapters a phone on the Wi-Fi can't reach: hypervisor/WSL/Docker switches, VPN and overlay tunnels
    private static readonly string[] VirtualMarkers =
    {
        "hyper-v", "vethernet", "virtualbox", "vmware", "virtual", "tap-", "tap adapter", "wintun", "wireguard",
        "tailscale", "zerotier", "openvpn", "hamachi", "radmin", "npcap", "loopback", "bluetooth", "docker", "wsl",
        "vpn", "pangp", "fortinet", "anyconnect", "cisco", "outline", "amnezia", "sing-box", "clash", "v2ray",
    };

    /// <summary>All private IPv4 addresses of up adapters, best first: real (non-virtual) adapters, then
    /// ones with a default gateway, then the address Windows routes the internet through, then
    /// Wi-Fi/Ethernet over other types. The first one is what the phone on the same Wi-Fi most likely sees;
    /// the QR dialog lets the user pick another if the PC has several networks.</summary>
    public static List<LanCandidate> LanCandidates()
    {
        var scored = new List<(LanCandidate C, int Score)>();
        var routeIp = DefaultRouteSource();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                var type = ni.NetworkInterfaceType;
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    type is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp)
                    continue;
                var text = (ni.Name + " " + ni.Description).ToLowerInvariant();
                var isVirtual = VirtualMarkers.Any(text.Contains);
                var isWifi = type == NetworkInterfaceType.Wireless80211;
                var isWired = type is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet
                    or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.Ethernet3Megabit;
                var props = ni.GetIPProperties();
                var hasGateway = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                var label = (isWifi ? "Wi-Fi" : isWired ? "кабель" : type.ToString()) + " · " + ni.Name;
                foreach (var u in props.UnicastAddresses)
                {
                    var a = u.Address;
                    if (a.AddressFamily != AddressFamily.InterNetwork || !IsPrivate(a))
                        continue;
                    var score = (isVirtual ? 0 : 8) + (hasGateway ? 4 : 0) +
                                (a.ToString() == routeIp ? 2 : 0) + (isWifi || isWired ? 1 : 0);
                    scored.Add((new LanCandidate(a.ToString(), label, isVirtual), score));
                }
            }
        }
        catch { /* no network info - no LAN link */ }
        return scored.OrderByDescending(x => x.Score)
            .Select(x => x.C)
            .GroupBy(c => c.Address)
            .Select(g => g.First())
            .ToList();
    }

    /// <summary>Source address Windows would use to reach the internet (UDP "connect" sends nothing).</summary>
    private static string? DefaultRouteSource()
    {
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect(new IPEndPoint(IPAddress.Parse("8.8.8.8"), 53));
            return (s.LocalEndPoint as IPEndPoint)?.Address.ToString();
        }
        catch { return null; }
    }

    private static bool IsPrivate(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
    }

    /// <param name="upstream">Proxy for each new connection to Telegram (the active DroverSwitch profile); null = direct.</param>
    public static void Start(int port, string secret, TgMtprotoRelay.UpstreamProvider upstream)
    {
        StopRelay();
        _port = port;
        _secret = secret;
        _startError = null;
        KillOldTgWsProxy();
        try
        {
            var relay = new TgMtprotoRelay(IPAddress.Any, port, secret, upstream);
            relay.ErrorChanged += () => StateChanged?.Invoke();
            relay.Start();
            _relay = relay;
        }
        catch (Exception ex)
        {
            _startError = ex is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse }
                ? $"порт {port} занят другой программой"
                : ex.Message;
        }
        StateChanged?.Invoke();
    }

    public static void Stop()
    {
        StopRelay();
        _startError = null;
        StateChanged?.Invoke();
    }

    private static void StopRelay()
    {
        var r = _relay;
        _relay = null;
        r?.Dispose();
    }

    // ------------------------------------------------------------ Windows Firewall

    private const string FirewallRuleName = "DroverSwitch Telegram";

    /// <summary>Whether our inbound allow rule exists and is for this DroverSwitch.exe (the rule of versions up to
    /// 0.2.21 was for tg-ws-proxy.exe and no longer lets phones in). Reading rules needs no admin.</summary>
    public static bool FirewallRuleExists()
    {
        var self = Environment.ProcessPath;
        return self is not null &&
               Netsh($"advfirewall firewall show rule name=\"{FirewallRuleName}\" verbose", out var output) &&
               output.Contains(self, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Command-line switch for the elevated run of DroverSwitch.exe that writes the rule.</summary>
    public const string FirewallArg = "--tgws-firewall";

    /// <summary>Adds an inbound allow rule for tg-ws-proxy.exe so phones on the Wi-Fi can connect: runs this
    /// same DroverSwitch.exe elevated with <see cref="FirewallArg"/> (one UAC prompt, which then names
    /// DroverSwitch rather than "Обработчик команд Windows"). Returns true when the rule is in place.</summary>
    public static bool AllowInFirewall()
    {
        try
        {
            var self = Environment.ProcessPath;
            if (self is null)
                return false;
            var psi = new ProcessStartInfo(self, $"{FirewallArg} \"{self}\"") { UseShellExecute = true, Verb = "runas" };
            using var p = Process.Start(psi);
            p?.WaitForExit(30000);
        }
        catch { /* UAC declined */ }
        return FirewallRuleExists();
    }

    /// <summary>The elevated part: removes every rule Windows made for the program (a dismissed
    /// "allow access" prompt leaves a Block rule, and block rules win over allow) and our old rule, then
    /// adds ours - inbound, TCP, all profiles (Windows often files home Wi-Fi as "public"). Access from
    /// the LAN stays protected by the proxy secret.</summary>
    /// <param name="exePath">DroverSwitch.exe of the user who asked - passed on the command line because,
    /// when a standard user types an admin's password into UAC, this elevated run is another account
    /// with another %APPDATA%.</param>
    public static bool ApplyFirewallRule(string exePath)
    {
        Netsh($"advfirewall firewall delete rule name=all program=\"{exePath}\"");
        Netsh($"advfirewall firewall delete rule name=\"{FirewallRuleName}\"");
        return Netsh($"advfirewall firewall add rule name=\"{FirewallRuleName}\" dir=in action=allow " +
                     $"program=\"{exePath}\" protocol=TCP profile=any enable=yes");
    }

    private static bool Netsh(string args) => Netsh(args, out _);

    private static bool Netsh(string args, out string output)
    {
        output = "";
        try
        {
            var psi = new ProcessStartInfo("netsh", args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(15000);
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    /// <summary>tg-ws-proxy.exe left by DroverSwitch up to 0.2.21 holds the same port - stop it.</summary>
    private static void KillOldTgWsProxy()
    {
        foreach (var p in Process.GetProcessesByName("tg-ws-proxy"))
        {
            try
            {
                if (p.MainModule?.FileName?.Equals(OldTgWsExe, StringComparison.OrdinalIgnoreCase) == true)
                {
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(3000);
                }
            }
            catch { /* not ours or already gone */ }
        }
    }
}
