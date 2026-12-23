using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DroverSwitch.Services;

/// <summary>
/// Local HTTP proxy without a password on 127.0.0.1, written into drover.ini instead of a proxy that needs a
/// login. It adds Proxy-Authorization itself and forwards to the profile active in DroverSwitch (HTTP, or SOCKS5
/// for CONNECT). Drover can only slip the password into requests that carry a User-Agent header, and Discord
/// 1.0.9273+'s updater sends a bare CONNECT - with a login proxy it got 407 and Discord hung on
/// "Update failed - retrying". Behind the bridge Drover always talks to a proxy without a password.
/// </summary>
public sealed class ProxyBridge : IDisposable
{
    private readonly TcpListener _listener;
    private readonly TgMtprotoRelay.UpstreamProvider _upstream;
    private readonly CancellationTokenSource _cts = new();

    public int Port { get; }
    public string? LastError { get; private set; }

    public ProxyBridge(int port, TgMtprotoRelay.UpstreamProvider upstream)
    {
        Port = port;
        _upstream = upstream;
        _listener = new TcpListener(IPAddress.Loopback, port);
    }

    /// <summary>Value for drover.ini.</summary>
    public string Url => $"http://127.0.0.1:{Port}";

    public void Start()
    {
        _listener.Start(256);
        // Task.Run: off the UI thread's SynchronizationContext - otherwise every await here resumes on the UI
        // thread and the proxy stops whenever the window is busy (Discord lost its connection after an update).
        _ = Task.Run(AcceptLoop);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { /* already stopped */ }
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { break; }
            _ = Task.Run(() => Handle(c));
        }
    }

    private async Task Handle(TcpClient client)
    {
        using var _c = client;
        client.NoDelay = true;
        TcpClient? up = null;
        try
        {
            var cs = client.GetStream();
            var (head, rest) = await ReadHead(cs, _cts.Token);
            if (head is null)
                return;
            var lines = head.Split("\r\n");
            var first = lines[0].Split(' ');
            if (first.Length < 3)
                return;
            var method = first[0];
            var target = first[1];
            var isConnect = method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase);

            // A request addressed to the bridge itself (origin-form "/path", not a proxied URL): local pages
            // such as the X Swift hand-off. Only for Host 127.0.0.1/localhost (no DNS-rebinding pages).
            if (!isConnect && target.StartsWith('/'))
            {
                var hostLine = Array.Find(lines, l => l.StartsWith("Host:", StringComparison.OrdinalIgnoreCase));
                var hostVal = hostLine?[5..].Trim() ?? "";
                var local = hostVal.StartsWith("127.0.0.1", StringComparison.Ordinal) || hostVal.StartsWith("localhost", StringComparison.OrdinalIgnoreCase);
                if (local && LocalApi is not null && target.StartsWith("/xswift/api/", StringComparison.Ordinal))
                {
                    var hdr = new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var l in lines.Skip(1))
                    {
                        var c = l.IndexOf(':');
                        if (c > 0) hdr[l[..c].Trim()] = l[(c + 1)..].Trim();
                    }
                    var len = hdr.TryGetValue("Content-Length", out var cl) && int.TryParse(cl, out var n0) ? n0 : 0;
                    if (len < 0 || len > 16384)
                    {
                        await Reply(cs, "413 Payload Too Large");
                        return;
                    }
                    var reqBody = new byte[len];
                    var got = Math.Min(rest.Length, len);
                    Array.Copy(rest, reqBody, got);
                    using (var t = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
                    {
                        t.CancelAfter(TimeSpan.FromSeconds(10));
                        while (got < len)
                        {
                            var r = await cs.ReadAsync(reqBody.AsMemory(got), t.Token);
                            if (r <= 0) return;
                            got += r;
                        }
                    }
                    var path = target.Split('?')[0];
                    LocalResponse? resp;
                    try { resp = await LocalApi(new LocalRequest(method.ToUpperInvariant(), path, hdr, Encoding.UTF8.GetString(reqBody))); }
                    catch { resp = new LocalResponse(500, "application/json", "{\"error\":\"internal\"}"); }
                    resp ??= new LocalResponse(404, "application/json", "{\"error\":\"not found\"}");
                    var rb = Encoding.UTF8.GetBytes(resp.Body);
                    await cs.WriteAsync(Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {resp.Status} {Reason(resp.Status)}\r\nContent-Type: {resp.ContentType}\r\nCache-Control: no-store\r\n" +
                        $"X-Content-Type-Options: nosniff\r\nContent-Length: {rb.Length}\r\nConnection: close\r\n\r\n"), _cts.Token);
                    await cs.WriteAsync(rb, _cts.Token);
                    return;
                }
                var html = local ? LocalPage?.Invoke(target) : null;
                if (html is null)
                {
                    await Reply(cs, "404 Not Found");
                    return;
                }
                var body = Encoding.UTF8.GetBytes(html);
                await cs.WriteAsync(Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\n" +
                    $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n"), _cts.Token);
                await cs.WriteAsync(body, _cts.Token);
                return;
            }

            var px = _upstream();
            if (px is not { IsSpecified: true } p)
            {
                await Reply(cs, "502 Bad Gateway");
                return;
            }

            up = new TcpClient { NoDelay = true };
            using (var t = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
            {
                t.CancelAfter(TimeSpan.FromSeconds(15));
                await up.ConnectAsync(p.Host, p.Port, t.Token);
            }
            var us = up.GetStream();

            if (p.IsSocks5)
            {
                if (!isConnect || !TrySplitHostPort(target, out var host, out var port))
                {
                    await Reply(cs, "501 Not Implemented");
                    return;
                }
                await Socks5Connect(us, p, host, port, _cts.Token);
                await Reply(cs, "200 Connection Established");
                if (rest.Length > 0)
                    await us.WriteAsync(rest, _cts.Token);
            }
            else
            {
                var sb = new StringBuilder(lines[0]).Append("\r\n");
                for (var i = 1; i < lines.Length; i++)
                {
                    var l = lines[i];
                    if (l.Length == 0)
                        continue;
                    if (l.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase))
                        continue;
                    // plain HTTP: one request per connection, so the next one can't go out without the header
                    if (!isConnect && (l.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase) ||
                                       l.StartsWith("Proxy-Connection:", StringComparison.OrdinalIgnoreCase)))
                        continue;
                    sb.Append(l).Append("\r\n");
                }
                if (p.IsAuth)
                    sb.Append("Proxy-Authorization: Basic ")
                      .Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(p.Login + ":" + p.Password))).Append("\r\n");
                if (!isConnect)
                    sb.Append("Connection: close\r\n");
                sb.Append("\r\n");
                await us.WriteAsync(Encoding.Latin1.GetBytes(sb.ToString()), _cts.Token);
                if (rest.Length > 0)
                    await us.WriteAsync(rest, _cts.Token);
            }
            LastError = null;

            using var done = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            var a = Pump(cs, us, done.Token);
            var b = Pump(us, cs, done.Token);
            await Task.WhenAny(a, b);
            done.Cancel();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
        finally
        {
            up?.Dispose();
        }
    }

    private static async Task<(string? Head, byte[] Body)> ReadHead(NetworkStream s, CancellationToken ct)
    {
        var buf = new byte[65536];
        var n = 0;
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(TimeSpan.FromSeconds(30));
        while (n < buf.Length)
        {
            var r = await s.ReadAsync(buf.AsMemory(n), t.Token);
            if (r <= 0)
                return (null, Array.Empty<byte>());
            n += r;
            var end = IndexOfHeadEnd(buf, n);
            if (end >= 0)
                return (Encoding.Latin1.GetString(buf, 0, end), buf.AsSpan(end + 4, n - end - 4).ToArray());
        }
        return (null, Array.Empty<byte>());
    }

    private static int IndexOfHeadEnd(byte[] b, int n)
    {
        for (var i = 0; i + 3 < n; i++)
            if (b[i] == '\r' && b[i + 1] == '\n' && b[i + 2] == '\r' && b[i + 3] == '\n')
                return i;
        return -1;
    }

    /// <summary>Path → HTML for requests sent to the bridge itself; null = 404.</summary>
    public Func<string, string?>? LocalPage { get; set; }

    /// <summary>A call to the bridge's own JSON API (/xswift/api/*, see <see cref="XSwiftLink"/>).</summary>
    public sealed record LocalRequest(string Method, string Path, System.Collections.Generic.IReadOnlyDictionary<string, string> Headers, string Body)
    {
        public string Header(string name) => Headers.TryGetValue(name, out var v) ? v : "";
    }

    public sealed record LocalResponse(int Status, string ContentType, string Body);

    public Func<LocalRequest, Task<LocalResponse?>>? LocalApi { get; set; }

    private static string Reason(int s) => s switch
    {
        200 => "OK", 400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden", 404 => "Not Found",
        409 => "Conflict", 429 => "Too Many Requests", _ => "Error",
    };

    private static Task Reply(NetworkStream s, string status) =>
        s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\n\r\n")).AsTask();

    private static async Task Pump(NetworkStream from, NetworkStream to, CancellationToken ct)
    {
        var buf = new byte[32768];
        try
        {
            while (true)
            {
                var n = await from.ReadAsync(buf, ct);
                if (n <= 0) break;
                await to.WriteAsync(buf.AsMemory(0, n), ct);
            }
        }
        catch { /* closed */ }
    }

    private static bool TrySplitHostPort(string target, out string host, out int port)
    {
        host = "";
        port = 0;
        var i = target.LastIndexOf(':');
        if (i <= 0 || !int.TryParse(target[(i + 1)..], out port))
            return false;
        host = target[..i].Trim('[', ']');
        return host.Length > 0;
    }

    private static async Task Socks5Connect(NetworkStream s, ParsedProxy px, string host, int port, CancellationToken ct)
    {
        await s.WriteAsync(px.IsAuth ? new byte[] { 5, 2, 0, 2 } : new byte[] { 5, 1, 0 }, ct);
        var r = new byte[2];
        await s.ReadExactlyAsync(r, ct);
        if (r[0] != 5 || r[1] == 0xff) throw new InvalidDataException("SOCKS5: метод отклонён");
        if (r[1] == 2)
        {
            var u = Encoding.UTF8.GetBytes(px.Login);
            var pw = Encoding.UTF8.GetBytes(px.Password);
            var a = new byte[3 + u.Length + pw.Length];
            a[0] = 1; a[1] = (byte)u.Length; u.CopyTo(a, 2); a[2 + u.Length] = (byte)pw.Length; pw.CopyTo(a, 3 + u.Length);
            await s.WriteAsync(a, ct);
            await s.ReadExactlyAsync(r, ct);
            if (r[1] != 0) throw new InvalidDataException("SOCKS5: неверный логин");
        }
        byte[] req;
        if (IPAddress.TryParse(host, out var ip))
        {
            var ab = ip.GetAddressBytes();
            req = new byte[4 + ab.Length + 2];
            req[3] = (byte)(ab.Length == 4 ? 1 : 4);
            ab.CopyTo(req, 4);
        }
        else
        {
            var hb = Encoding.ASCII.GetBytes(host);
            req = new byte[5 + hb.Length + 2];
            req[3] = 3; req[4] = (byte)hb.Length;
            hb.CopyTo(req, 5);
        }
        req[0] = 5; req[1] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(req.Length - 2), (ushort)port);
        await s.WriteAsync(req, ct);
        var resp = new byte[4];
        await s.ReadExactlyAsync(resp, ct);
        if (resp[1] != 0) throw new InvalidDataException($"SOCKS5: ошибка {resp[1]}");
        var rest = resp[3] switch { 1 => 6, 4 => 18, 3 => -1, _ => throw new InvalidDataException("SOCKS5: ответ") };
        if (rest < 0)
        {
            var l = new byte[1];
            await s.ReadExactlyAsync(l, ct);
            rest = l[0] + 2;
        }
        await s.ReadExactlyAsync(new byte[rest], ct);
    }
}
