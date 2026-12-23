using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DroverSwitch.Services;

/// <summary>
/// Proxy tokens of X Swift (our browser extension) and its config encoder: <c>[key::]iv:data</c>,
/// data = AES-256-GCM(JSON {scheme, host, port, username, password, label}), key = UTF-8 of the key string
/// padded with '0' / cut to 32 chars (as X Swift's decryptToken), iv 12 bytes, base64; the GCM tag is the last
/// 16 bytes of data (WebCrypto layout). Without "key::" the default key is used.
/// </summary>
public static class XSwiftToken
{
    public const string DefaultKey = "x-swift-proxy-2024";

    public sealed record Config(string Scheme, string Host, int Port, string Username, string Password, string Label);

    private static readonly Regex Shape = new(@"\A(?:([^\s:]{1,64})::)?([A-Za-z0-9+/]{16}):([A-Za-z0-9+/]+={0,2})\z", RegexOptions.Compiled);

    public static bool LooksLike(string? s) => s is not null && Shape.IsMatch(s.Trim());

    /// <summary>Decrypts "[key::]iv:data"; <paramref name="key"/> overrides the key (the token then has no "key::").</summary>
    public static Config? Decrypt(string? input, string? key = null)
    {
        var m = Shape.Match((input ?? "").Trim());
        if (!m.Success) return null;
        try
        {
            var k = KeyBytes(key ?? (m.Groups[1].Success ? m.Groups[1].Value : DefaultKey));
            var iv = Convert.FromBase64String(m.Groups[2].Value);
            var data = Convert.FromBase64String(m.Groups[3].Value);
            if (k is null || iv.Length != 12 || data.Length <= 16) return null;
            var plain = new byte[data.Length - 16];
            using (var aes = new AesGcm(k, 16))
                aes.Decrypt(iv, data.AsSpan(0, plain.Length), data.AsSpan(plain.Length), plain);
            using var doc = JsonDocument.Parse(plain);
            var r = doc.RootElement;
            string S(string n) => r.TryGetProperty(n, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString()) : "";
            var port = int.TryParse(S("port"), out var p) ? p : 0;
            var host = S("host").Trim();
            if (host.Length == 0 || port is < 1 or > 65535) return null;
            var scheme = S("scheme").Trim().ToLowerInvariant();
            if (scheme.Length == 0) scheme = S("type").Trim().ToLowerInvariant();
            if (scheme is "" or "https") scheme = "http";
            if (scheme is "socks" or "socks5h") scheme = "socks5";
            var label = S("label").Trim();
            if (label.Length == 0) label = S("name").Trim();
            if (label.Length == 0 && m.Groups[1].Success && key is null) label = m.Groups[1].Value; // old tokens: name = key
            return new Config(scheme, host, port, S("username"), S("password"), label);
        }
        catch { return null; }
    }

    /// <summary>"[key::]iv:data" for X Swift.</summary>
    public static string Encrypt(Config c, string key, bool withKey)
    {
        var k = KeyBytes(key) ?? throw new ArgumentException("bad key");
        var json = JsonSerializer.SerializeToUtf8Bytes(new
        {
            scheme = c.Scheme, host = c.Host, port = c.Port, username = c.Username, password = c.Password, label = c.Label,
        });
        var iv = RandomNumberGenerator.GetBytes(12);
        var data = new byte[json.Length + 16];
        using (var aes = new AesGcm(k, 16))
            aes.Encrypt(iv, json, data.AsSpan(0, json.Length), data.AsSpan(json.Length));
        var body = Convert.ToBase64String(iv) + ":" + Convert.ToBase64String(data);
        return withKey ? key + "::" + body : body;
    }

    /// <summary>Random key like the encoder's (16 letters/digits).</summary>
    public static string RandomKey()
    {
        const string abc = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        return new string(RandomNumberGenerator.GetBytes(16).Select(b => abc[b % abc.Length]).ToArray());
    }

    /// <summary>The URL DroverSwitch stores (drover.ini format; login only for HTTP).</summary>
    public static string ToUrl(Config c)
    {
        var auth = c.Scheme == "http" && c.Username.Length > 0 ? $"{c.Username}:{c.Password}@" : "";
        return $"{c.Scheme}://{auth}{c.Host}:{c.Port}";
    }

    public static Config FromUrl(string url, string label)
    {
        var p = ParsedProxy.Parse(url);
        return new Config(p.IsSocks5 ? "socks5" : "http", p.Host, p.Port, p.Login, p.Password, label);
    }

    private static byte[]? KeyBytes(string key)
    {
        var s = key.Length >= 32 ? key[..32] : key.PadRight(32, '0');
        var b = Encoding.UTF8.GetBytes(s);
        return b.Length == 32 ? b : null;
    }
}
