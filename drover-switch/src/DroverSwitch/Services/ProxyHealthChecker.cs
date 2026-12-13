using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace DroverSwitch.Services;

/// <summary>
/// Tests whether Discord is actually reachable through a given proxy. Opens a real tunnel to
/// discord.com (an HTTP CONNECT for http proxies, a SOCKS5 handshake for socks5 ones, or a plain
/// TCP connect for "Direct"), then does a genuine TLS handshake and HTTP request over it - some
/// proxies answer "200 Connection established" optimistically without the upstream connection
/// actually working, and DPI-based blocking often lets a bare TCP/CONNECT through but resets the
/// connection once it sees the TLS ClientHello's SNI. A successful handshake + HTTP response is
/// the only way to tell those apart from a proxy that genuinely reaches Discord.
/// </summary>
public static class ProxyHealthChecker
{
    private const string ProbeHost = "discord.com";
    private const int ProbePort = 443;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>Reachable + how long the whole probe (tunnel + TLS + HTTP round trip) took, in ms.</summary>
    public static async Task<(bool Reachable, long? LatencyMs)> CheckAsync(string proxyUrl, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Timeout);

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var proxy = ParsedProxy.Parse(proxyUrl);

            var ok = !proxy.IsSpecified
                ? await CheckDirectAsync(cts.Token)
                : proxy.IsSocks5
                    ? await CheckSocks5Async(proxy, cts.Token)
                    // HTTP (and the unknown-protocol fallback, same as drover treats it) goes through CONNECT.
                    : await CheckHttpConnectAsync(proxy, cts.Token);

            return ok ? (true, stopwatch.ElapsedMilliseconds) : (false, null);
        }
        catch
        {
            return (false, null);
        }
    }

    // Telegram data centers (DC2, DC4) - reachable through the proxy = the Telegram module will work over it.
    private static readonly string[] TelegramProbeIps = { "149.154.167.51", "149.154.167.91" };

    /// <summary>Whether a TCP tunnel to a Telegram DC opens through this proxy (HTTP CONNECT 2xx / SOCKS5 success,
    /// with login when the URL has one). Any of the probed DCs is enough.</summary>
    public static async Task<bool> CheckTelegramAsync(string proxyUrl, CancellationToken ct = default)
    {
        ParsedProxy proxy;
        try { proxy = ParsedProxy.Parse(proxyUrl); }
        catch { return false; }
        foreach (var ip in TelegramProbeIps)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Timeout);
            try
            {
                using var tcp = new TcpClient();
                if (!proxy.IsSpecified)
                {
                    await tcp.ConnectAsync(ip, 443, cts.Token);
                    return true;
                }
                await tcp.ConnectAsync(proxy.Host, proxy.Port, cts.Token);
                var s = tcp.GetStream();
                if (proxy.IsSocks5 ? await Socks5TunnelAsync(s, proxy, ip, cts.Token) : await HttpTunnelAsync(s, proxy, ip, cts.Token))
                    return true;
            }
            catch { /* next DC */ }
        }
        return false;
    }

    private static async Task<bool> HttpTunnelAsync(NetworkStream s, ParsedProxy proxy, string ip, CancellationToken ct)
    {
        var sb = new StringBuilder($"CONNECT {ip}:443 HTTP/1.1\r\nHost: {ip}:443\r\n");
        if (proxy.IsAuth)
            sb.Append("Proxy-Authorization: Basic ")
              .Append(Convert.ToBase64String(Encoding.UTF8.GetBytes($"{proxy.Login}:{proxy.Password}"))).Append("\r\n");
        sb.Append("\r\n");
        await s.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct);
        var parts = (await ReadLineAsync(s, ct)).Split(' ', 3);
        return parts.Length >= 2 && parts[1].StartsWith('2');
    }

    private static async Task<bool> Socks5TunnelAsync(NetworkStream s, ParsedProxy proxy, string ip, CancellationToken ct)
    {
        await s.WriteAsync(proxy.IsAuth ? new byte[] { 5, 2, 0, 2 } : new byte[] { 5, 1, 0 }, ct);
        var m = await ReadExactAsync(s, 2, ct);
        if (m[0] != 5 || m[1] == 0xff)
            return false;
        if (m[1] == 2)
        {
            var u = Encoding.UTF8.GetBytes(proxy.Login);
            var p = Encoding.UTF8.GetBytes(proxy.Password);
            var a = new byte[3 + u.Length + p.Length];
            a[0] = 1; a[1] = (byte)u.Length; u.CopyTo(a, 2); a[2 + u.Length] = (byte)p.Length; p.CopyTo(a, 3 + u.Length);
            await s.WriteAsync(a, ct);
            if ((await ReadExactAsync(s, 2, ct))[1] != 0)
                return false;
        }
        var req = new byte[10];
        req[0] = 5; req[1] = 1; req[3] = 1;
        System.Net.IPAddress.Parse(ip).GetAddressBytes().CopyTo(req, 4);
        req[8] = 443 >> 8; req[9] = 443 & 0xff;
        await s.WriteAsync(req, ct);
        var r = await ReadExactAsync(s, 2, ct);
        return r[0] == 5 && r[1] == 0;
    }

    private static async Task<bool> CheckDirectAsync(CancellationToken ct)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(ProbeHost, ProbePort, ct);
        return await VerifyTunnelAsync(tcp.GetStream(), ct);
    }

    private static async Task<bool> CheckHttpConnectAsync(ParsedProxy proxy, CancellationToken ct)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(proxy.Host, proxy.Port, ct);

        var sb = new StringBuilder();
        sb.Append($"CONNECT {ProbeHost}:{ProbePort} HTTP/1.1\r\n");
        sb.Append($"Host: {ProbeHost}:{ProbePort}\r\n");
        if (proxy.IsAuth)
        {
            var creds = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{proxy.Login}:{proxy.Password}"));
            sb.Append($"Proxy-Authorization: Basic {creds}\r\n");
        }
        sb.Append("Connection: close\r\n\r\n");

        var requestBytes = Encoding.ASCII.GetBytes(sb.ToString());

        var stream = tcp.GetStream();
        await stream.WriteAsync(requestBytes, ct);

        var statusLine = await ReadLineAsync(stream, ct);
        // "HTTP/1.1 200 Connection established" (or 200 OK) means the proxy is willing to tunnel -
        // not proof that the tunnel actually reaches Discord; some proxies answer this immediately
        // and optimistically before (or without) actually connecting upstream.
        var parts = statusLine.Split(' ', 3);
        if (parts.Length < 2 || !parts[1].StartsWith('2'))
            return false;

        // Drain the rest of the proxy's response headers up to the blank line, so none of them
        // end up mixed into the TLS handshake that follows.
        string line;
        do
        {
            line = await ReadLineAsync(stream, ct);
        } while (line.Length > 0);

        return await VerifyTunnelAsync(stream, ct);
    }

    private static async Task<bool> CheckSocks5Async(ParsedProxy proxy, CancellationToken ct)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(proxy.Host, proxy.Port, ct);
        var stream = tcp.GetStream();

        // Greeting: SOCKS5, 1 method offered, "no authentication".
        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, ct);
        var chosen = await ReadExactAsync(stream, 2, ct);
        if (chosen[0] != 0x05 || chosen[1] != 0x00)
            return false; // server wants auth we don't support, or rejected us outright.

        var domainBytes = Encoding.ASCII.GetBytes(ProbeHost);
        var request = new byte[7 + domainBytes.Length];
        request[0] = 0x05; // version
        request[1] = 0x01; // CONNECT
        request[2] = 0x00; // reserved
        request[3] = 0x03; // ATYP = domain name
        request[4] = (byte)domainBytes.Length;
        Array.Copy(domainBytes, 0, request, 5, domainBytes.Length);
        request[5 + domainBytes.Length] = (byte)(ProbePort >> 8);
        request[6 + domainBytes.Length] = (byte)(ProbePort & 0xFF);

        await stream.WriteAsync(request, ct);

        var reply = await ReadExactAsync(stream, 4, ct);
        if (reply[0] != 0x05 || reply[1] != 0x00)
            return false;

        // Drain the rest of the reply (bound address/port) so we don't leave the socket mid-frame.
        var remaining = reply[3] switch
        {
            0x01 => 4 + 2,
            0x03 => (await ReadExactAsync(stream, 1, ct))[0] + 2,
            0x04 => 16 + 2,
            _ => 0,
        };
        if (remaining > 0)
            await ReadExactAsync(stream, remaining, ct);

        return await VerifyTunnelAsync(stream, ct);
    }

    /// <summary>
    /// Proves the tunnel actually reaches Discord: a real TLS handshake (with normal certificate
    /// validation - a blocking appliance terminating TLS itself would fail this) followed by a
    /// minimal HTTP request/response round trip.
    /// </summary>
    private static async Task<bool> VerifyTunnelAsync(Stream rawStream, CancellationToken ct)
    {
        using var ssl = new SslStream(rawStream, leaveInnerStreamOpen: false);
        await ssl.AuthenticateAsClientAsync(
            new SslClientAuthenticationOptions { TargetHost = ProbeHost }, ct);

        var request = Encoding.ASCII.GetBytes(
            $"HEAD / HTTP/1.1\r\nHost: {ProbeHost}\r\nConnection: close\r\n\r\n");
        await ssl.WriteAsync(request, ct);

        var buffer = new byte[16];
        var read = await ssl.ReadAsync(buffer, ct);
        return read > 0;
    }

    private static async Task<byte[]> ReadExactAsync(Stream stream, int count, CancellationToken ct)
    {
        var buffer = new byte[count];
        var offset = 0;
        while (offset < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct);
            if (read == 0)
                throw new IOException("Соединение закрыто прокси раньше ответа.");
            offset += read;
        }
        return buffer;
    }

    private static async Task<string> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        var bytes = new List<byte>();
        var buffer = new byte[1];
        while (bytes.Count < 8192)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, 1), ct);
            if (read == 0)
                break;
            if (buffer[0] == (byte)'\n')
                break;
            if (buffer[0] != (byte)'\r')
                bytes.Add(buffer[0]);
        }
        return Encoding.ASCII.GetString(bytes.ToArray());
    }
}
