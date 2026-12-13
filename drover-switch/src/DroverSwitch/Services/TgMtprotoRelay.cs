using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DroverSwitch.Services;

/// <summary>
/// Local proxy for Telegram on one port, two protocols told apart by the first byte:
/// SOCKS5 (0x05; login "tg", password = the secret) - plain byte forwarding, no extra encryption on this local
/// hop, and the client picks the Telegram address itself (media/CDN DCs included). New links use this.
/// MTProto (anything else) - kept so proxies already added in Telegram keep working. Described below:
///
/// Local MTProto proxy for Telegram (PC and phones on the same Wi-Fi) that reaches Telegram's data centers
/// through the proxy that is active in DroverSwitch - an HTTP proxy via CONNECT (what Discord uses too), so no
/// third-party relay (Cloudflare Worker, tg-ws-proxy) is involved. Telegram clients keep the same
/// tg://proxy link (dd + secret): only the way out changed.
///
/// Protocol (obfuscated2, same as the reference MTProxy / alexbers mtprotoproxy without an ad tag):
/// the client's 64-byte init is decrypted with AES-256-CTR, key = SHA256(init[8..40] + secret),
/// iv = init[40..56] (the reverse of those 48 bytes gives the key/iv for the other direction);
/// bytes 56..60 are the transport tag, 60..62 the DC number. Towards the DC a fresh init is sent with the
/// same tag (key/iv taken straight from it, no secret), and the stream is re-encrypted both ways.
/// </summary>
public sealed class TgMtprotoRelay : IDisposable
{
    /// <summary>Upstream for a new connection: null = direct; otherwise the parsed proxy URL.</summary>
    public delegate ParsedProxy? UpstreamProvider();

    private static readonly string[] DcAddresses =
    {
        "149.154.175.50", "149.154.167.51", "149.154.175.100", "149.154.167.91", "149.154.171.5",
    };

    private static readonly uint[] KnownTags = { 0xdddddddd, 0xeeeeeeee, 0xefefefef };

    private readonly byte[] _secret;
    private readonly byte[] _socksPassword;
    public const string SocksUser = "tg";
    private readonly UpstreamProvider _upstream;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();

    /// <summary>Last connection error (for the status line); cleared by a successful connection.</summary>
    public string? LastError { get; private set; }
    public event Action? ErrorChanged;

    public TgMtprotoRelay(IPAddress listen, int port, string secretHex, UpstreamProvider upstream)
    {
        _secret = Convert.FromHexString(secretHex);
        if (_secret.Length != 16)
            throw new ArgumentException("secret must be 32 hex chars");
        _socksPassword = Encoding.ASCII.GetBytes(secretHex);
        _upstream = upstream;
        _listener = new TcpListener(listen, port);
    }

    public void Start()
    {
        _listener.Start(128);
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
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { break; }
            _ = Task.Run(() => Handle(client));
        }
    }

    private void SetError(string? e)
    {
        if (e == LastError) return;
        LastError = e;
        ErrorChanged?.Invoke();
    }

    private async Task Handle(TcpClient client)
    {
        using var _c = client;
        client.NoDelay = true;
        TcpClient? dc = null;
        try
        {
            var cs = client.GetStream();
            var init = new byte[64];
            using (var t = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
            {
                t.CancelAfter(TimeSpan.FromSeconds(15));
                await cs.ReadExactlyAsync(init.AsMemory(0, 1), t.Token);
                if (init[0] == 5)
                {
                    dc = await SocksHandshake(cs, t.Token);
                    if (dc is null)
                        return;
                }
                else
                    await cs.ReadExactlyAsync(init.AsMemory(1, 63), t.Token);
            }
            if (dc is not null)
            {
                SetError(null);
                var dstream = dc.GetStream();
                using var both = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                var a = Raw(cs, dstream, both.Token);
                var b = Raw(dstream, cs, both.Token);
                await Task.WhenAny(a, b);
                both.Cancel();
                return;
            }

            // client side ciphers
            var pre = init.AsSpan(8, 48).ToArray();
            var rev = (byte[])pre.Clone();
            Array.Reverse(rev);
            var clientDec = new AesCtr(Sha256(pre.AsSpan(0, 32), _secret), pre.AsSpan(32, 16));
            var clientEnc = new AesCtr(Sha256(rev.AsSpan(0, 32), _secret), rev.AsSpan(32, 16));
            var plain = (byte[])init.Clone();
            clientDec.Transform(plain);
            var tag = BinaryPrimitives.ReadUInt32LittleEndian(plain.AsSpan(56, 4));
            if (Array.IndexOf(KnownTags, tag) < 0)
                return; // wrong secret or not MTProto - drop silently like MTProxy does
            var dcIdx = Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(plain.AsSpan(60, 2)));
            if (dcIdx < 1 || dcIdx > DcAddresses.Length)
                dcIdx = 2;

            dc = await ConnectDc(DcAddresses[dcIdx - 1], 443);
            var ds = dc.GetStream();

            // DC side: fresh obfuscated2 init with the same transport tag
            var rnd = NewDcInit(tag);
            var dpre = rnd.AsSpan(8, 48).ToArray();
            var drev = (byte[])dpre.Clone();
            Array.Reverse(drev);
            var dcEnc = new AesCtr(dpre.AsSpan(0, 32).ToArray(), dpre.AsSpan(32, 16));
            var dcDec = new AesCtr(drev.AsSpan(0, 32).ToArray(), drev.AsSpan(32, 16));
            var encInit = (byte[])rnd.Clone();
            dcEnc.Transform(encInit);
            Buffer.BlockCopy(encInit, 56, rnd, 56, 8);
            await ds.WriteAsync(rnd, _cts.Token);
            SetError(null);

            using var done = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            var up = Pump(cs, ds, clientDec, dcEnc, done.Token);
            var down = Pump(ds, cs, dcDec, clientEnc, done.Token);
            await Task.WhenAny(up, down);
            done.Cancel();
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidDataException or EndOfStreamException)
        {
            if (ex is InvalidDataException or SocketException)
                SetError(ex.Message);
        }
        finally
        {
            dc?.Dispose();
        }
    }

    /// <summary>SOCKS5 server handshake (RFC 1928/1929): username/password required, password = secret, any
    /// username; CONNECT only. Returns the upstream connection, or null after a refusal was sent.</summary>
    private async Task<TcpClient?> SocksHandshake(NetworkStream cs, CancellationToken ct)
    {
        var b = new byte[256];
        await cs.ReadExactlyAsync(b.AsMemory(0, 1), ct);
        int nMethods = b[0];
        await cs.ReadExactlyAsync(b.AsMemory(0, nMethods), ct);
        if (Array.IndexOf(b, (byte)2, 0, nMethods) < 0)
        {
            await cs.WriteAsync(new byte[] { 5, 0xff }, ct);
            return null;
        }
        await cs.WriteAsync(new byte[] { 5, 2 }, ct);

        await cs.ReadExactlyAsync(b.AsMemory(0, 2), ct);            // ver 1, username length
        await cs.ReadExactlyAsync(b.AsMemory(0, b[1]), ct);         // username - not checked
        await cs.ReadExactlyAsync(b.AsMemory(0, 1), ct);
        int plen = b[0];
        await cs.ReadExactlyAsync(b.AsMemory(0, plen), ct);
        if (!CryptographicOperations.FixedTimeEquals(b.AsSpan(0, plen), _socksPassword))
        {
            await cs.WriteAsync(new byte[] { 1, 1 }, ct);
            return null;
        }
        await cs.WriteAsync(new byte[] { 1, 0 }, ct);

        await cs.ReadExactlyAsync(b.AsMemory(0, 4), ct);            // ver, cmd, rsv, atyp
        var cmd = b[1];
        string host;
        switch (b[3])
        {
            case 1:
                await cs.ReadExactlyAsync(b.AsMemory(0, 4), ct);
                host = new IPAddress(b.AsSpan(0, 4)).ToString();
                break;
            case 4:
                await cs.ReadExactlyAsync(b.AsMemory(0, 16), ct);
                host = new IPAddress(b.AsSpan(0, 16)).ToString();
                break;
            case 3:
                await cs.ReadExactlyAsync(b.AsMemory(0, 1), ct);
                int len = b[0];
                await cs.ReadExactlyAsync(b.AsMemory(0, len), ct);
                host = Encoding.ASCII.GetString(b, 0, len);
                break;
            default:
                await cs.WriteAsync(new byte[] { 5, 8, 0, 1, 0, 0, 0, 0, 0, 0 }, ct);
                return null;
        }
        await cs.ReadExactlyAsync(b.AsMemory(0, 2), ct);
        int port = BinaryPrimitives.ReadUInt16BigEndian(b);
        if (cmd != 1)
        {
            await cs.WriteAsync(new byte[] { 5, 7, 0, 1, 0, 0, 0, 0, 0, 0 }, ct);
            return null;
        }

        TcpClient up;
        try
        {
            up = await ConnectDc(host, port);
        }
        catch (Exception ex)
        {
            if (ex is InvalidDataException or SocketException)
                SetError(ex.Message);
            await cs.WriteAsync(new byte[] { 5, 5, 0, 1, 0, 0, 0, 0, 0, 0 }, ct);
            return null;
        }
        await cs.WriteAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 }, ct);
        return up;
    }

    private static async Task Raw(NetworkStream from, NetworkStream to, CancellationToken ct)
    {
        var buf = new byte[65536];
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

    private static async Task Pump(NetworkStream from, NetworkStream to, AesCtr dec, AesCtr enc, CancellationToken ct)
    {
        var buf = new byte[16384];
        try
        {
            while (true)
            {
                var n = await from.ReadAsync(buf, ct);
                if (n <= 0) break;
                dec.Transform(buf, n);
                enc.Transform(buf, n);
                await to.WriteAsync(buf.AsMemory(0, n), ct);
            }
        }
        catch { /* closed */ }
    }

    private static byte[] NewDcInit(uint tag)
    {
        var rnd = new byte[64];
        while (true)
        {
            RandomNumberGenerator.Fill(rnd);
            var first = BinaryPrimitives.ReadUInt32LittleEndian(rnd);
            var second = BinaryPrimitives.ReadUInt32LittleEndian(rnd.AsSpan(4));
            if (rnd[0] == 0xef || second == 0) continue;
            if (first is 0x44414548 /*HEAD*/ or 0x54534f50 /*POST*/ or 0x20544547 /*GET */ or 0x4954504f /*OPTI*/
                or 0xdddddddd or 0xeeeeeeee or 0x02010316) continue;
            break;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(rnd.AsSpan(56), tag);
        return rnd;
    }

    private async Task<TcpClient> ConnectDc(string ip, int port)
    {
        var p = _upstream();
        var c = new TcpClient { NoDelay = true };
        using var t = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        t.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            if (p is not { IsSpecified: true } px)
            {
                await c.ConnectAsync(ip, port, t.Token);
                return c;
            }
            await c.ConnectAsync(px.Host, px.Port, t.Token);
            var s = c.GetStream();
            if (px.IsSocks5)
                await Socks5Connect(s, px, ip, port, t.Token);
            else
                await HttpConnect(s, px, ip, port, t.Token);
            return c;
        }
        catch
        {
            c.Dispose();
            throw;
        }
    }

    private static async Task HttpConnect(NetworkStream s, ParsedProxy px, string ip, int port, CancellationToken ct)
    {
        var hp = ip.Contains(':') ? $"[{ip}]:{port}" : $"{ip}:{port}";
        var sb = new StringBuilder($"CONNECT {hp} HTTP/1.1\r\nHost: {hp}\r\n");
        if (px.IsAuth)
            sb.Append("Proxy-Authorization: Basic ")
              .Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(px.Login + ":" + px.Password))).Append("\r\n");
        sb.Append("\r\n");
        await s.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct);

        // read the response head byte by byte so no tunneled bytes are swallowed
        var head = new List<byte>(256);
        var one = new byte[1];
        while (head.Count < 8192)
        {
            if (await s.ReadAsync(one, ct) <= 0) throw new InvalidDataException("прокси закрыл соединение");
            head.Add(one[0]);
            var n = head.Count;
            if (n >= 4 && head[n - 4] == '\r' && head[n - 3] == '\n' && head[n - 2] == '\r' && head[n - 1] == '\n')
                break;
        }
        var status = Encoding.ASCII.GetString(head.ToArray()).Split("\r\n")[0];
        var parts = status.Split(' ');
        if (parts.Length < 2 || parts[1] != "200")
            throw new InvalidDataException($"прокси ответил: {status}");
    }

    private static async Task Socks5Connect(NetworkStream s, ParsedProxy px, string ip, int port, CancellationToken ct)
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
        if (IPAddress.TryParse(ip, out var addr))
        {
            var ab = addr.GetAddressBytes();
            req = new byte[6 + ab.Length];
            req[3] = (byte)(ab.Length == 4 ? 1 : 4);
            ab.CopyTo(req, 4);
        }
        else
        {
            var nb = Encoding.ASCII.GetBytes(ip);
            req = new byte[7 + nb.Length];
            req[3] = 3; req[4] = (byte)nb.Length;
            nb.CopyTo(req, 5);
        }
        req[0] = 5; req[1] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(req.Length - 2), (ushort)port);
        await s.WriteAsync(req, ct);
        var resp = new byte[10];
        await s.ReadExactlyAsync(resp.AsMemory(0, 4), ct);
        if (resp[1] != 0) throw new InvalidDataException($"SOCKS5: ошибка {resp[1]}");
        var rest = resp[3] switch { 1 => 6, 4 => 18, 3 => -1, _ => throw new InvalidDataException("SOCKS5: ответ") };
        if (rest < 0)
        {
            await s.ReadExactlyAsync(resp.AsMemory(0, 1), ct);
            rest = resp[0] + 2;
        }
        await s.ReadExactlyAsync(new byte[rest], ct);
    }

    private static byte[] Sha256(ReadOnlySpan<byte> a, byte[] b)
    {
        var buf = new byte[a.Length + b.Length];
        a.CopyTo(buf);
        b.CopyTo(buf, a.Length);
        return SHA256.HashData(buf);
    }

    /// <summary>AES-256-CTR with a 128-bit big-endian counter (what MTProto obfuscation uses).</summary>
    private sealed class AesCtr
    {
        private readonly ICryptoTransform _ecb;
        private const int Batch = 4096;
        private readonly byte[] _counter = new byte[16];
        private readonly byte[] _counters = new byte[Batch];
        private readonly byte[] _stream = new byte[Batch];
        private int _pos = Batch;

        public AesCtr(byte[] key, ReadOnlySpan<byte> iv)
        {
            var aes = Aes.Create();
            aes.Key = key;
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.None;
            _ecb = aes.CreateEncryptor();
            iv.CopyTo(_counter);
        }

        public void Transform(byte[] data, int count) => Transform(data.AsSpan(0, count));

        public void Transform(Span<byte> data)
        {
            var i = 0;
            while (i < data.Length)
            {
                if (_pos == Batch)
                {
                    for (var k = 0; k < Batch; k += 16)
                    {
                        Buffer.BlockCopy(_counter, 0, _counters, k, 16);
                        for (var j = 15; j >= 0 && ++_counter[j] == 0; j--) { }
                    }
                    _ecb.TransformBlock(_counters, 0, Batch, _stream, 0);
                    _pos = 0;
                }
                var n = Math.Min(Batch - _pos, data.Length - i);
                for (var k = 0; k < n; k++) data[i + k] ^= _stream[_pos + k];
                _pos += n;
                i += n;
            }
        }
    }
}
