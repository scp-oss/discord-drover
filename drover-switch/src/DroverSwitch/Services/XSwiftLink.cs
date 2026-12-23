using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DroverSwitch.Models;

namespace DroverSwitch.Services;

/// <summary>
/// "Синк с X Swift": small JSON API on the bridge (http://127.0.0.1:&lt;bridge&gt;/xswift/api/*) for the X Swift
/// browser extension. Protocol: docs/xswift-link.md.
///  - Only browser extensions get in: Origin must be chrome-extension:// or moz-extension:// and the request must
///    carry the X-XSwift-Api header (a web page can't add it without a CORS preflight, which the bridge never
///    answers; and without CORS headers a page can't read any reply).
///  - First connection = the user's "Разрешить" in a dialog; then the extension holds a random token
///    (only its SHA-256 is kept in settings.json).
///  - What the extension can do: read status (version, bridge, active profile) and send one proxy at a time,
///    which is added as a profile (or updates the profile with the same host:port).
/// </summary>
public sealed class XSwiftLink
{
    public const int ApiVersion = 1;
    private const int MaxPairings = 8;

    private readonly AppSettings _settings;
    private readonly Action _save;
    private readonly Func<int> _bridgePort;
    private readonly Func<string, bool> _askPair;                         // UI thread: origin → allowed?
    private readonly Func<string, string, (string Name, bool Updated)?> _addProxy; // UI thread: label, url
    private readonly SemaphoreSlim _dialog = new(1, 1);
    private DateTime _deniedUntil = DateTime.MinValue;

    public XSwiftLink(AppSettings settings, Action save, Func<int> bridgePort, Func<string, bool> askPair,
        Func<string, string, (string Name, bool Updated)?> addProxy)
    {
        _settings = settings;
        _save = save;
        _bridgePort = bridgePort;
        _askPair = askPair;
        _addProxy = addProxy;
    }

    public static string Version =>
        typeof(XSwiftLink).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "0";

    public async Task<ProxyBridge.LocalResponse?> HandleAsync(ProxyBridge.LocalRequest r)
    {
        var origin = r.Header("Origin");
        if (!IsExtensionOrigin(origin) || r.Header("X-XSwift-Api") != "1")
            return Json(403, new { error = "forbidden" });

        var paired = FindPairing(origin, r.Header("X-XSwift-Token"));
        switch (r.Method, r.Path)
        {
            case ("GET", "/xswift/api/status"):
            case ("POST", "/xswift/api/status"): // Chrome шлёт Origin у расширения только с POST
                return Json(200, new
                {
                    app = "DroverSwitch",
                    version = Version,
                    api = ApiVersion,
                    paired = paired is not null,
                    bridge = $"http://127.0.0.1:{_bridgePort()}",
                    active = paired is null ? null : _settings.ActiveProfileName,
                    profiles = paired is null ? (int?)null : _settings.Profiles.Count,
                });

            case ("POST", "/xswift/api/pair"):
                return await PairAsync(origin);

            case ("POST", "/xswift/api/unpair"):
                if (paired is null) return Json(401, new { error = "not paired" });
                _settings.XSwiftPairings.Remove(paired);
                _save();
                return Json(200, new { ok = true });

            case ("POST", "/xswift/api/proxy"):
            {
                if (paired is null) return Json(401, new { error = "not paired" });
                // Прокси приходит только зашифрованным: токен X Swift "iv:data", ключ — первые 32 символа
                // SHA-256 токена подключения (он есть у обеих сторон и по сети не ходит).
                string tok;
                try
                {
                    using var doc = JsonDocument.Parse(r.Body);
                    tok = (doc.RootElement.TryGetProperty("token", out var t) ? t.GetString() : null) ?? "";
                }
                catch { return Json(400, new { error = "bad json" }); }
                var cfg = tok.Length <= 4096 ? XSwiftToken.Decrypt(tok, paired.TokenSha256![..32]) : null;
                if (cfg is null)
                    return Json(400, new { error = "cannot decrypt" });
                var label = new string(cfg.Label.Where(c => !char.IsControl(c)).ToArray()).Trim();
                if (label.Length > 60) label = label[..60];
                if (cfg.Scheme is not ("http" or "socks5"))
                    return Json(400, new { error = "unsupported proxy" });
                var url = XSwiftToken.ToUrl(cfg);
                var p = ParsedProxy.Parse(url);
                if (!p.IsSpecified)
                    return Json(400, new { error = "unsupported proxy" });
                if (p.Host is "127.0.0.1" or "localhost" && p.Port == _bridgePort())
                    return Json(400, new { error = "that is DroverSwitch's own bridge" });
                var res = await OnUi(() => _addProxy(label.Length > 0 ? label : $"{p.Host}:{p.Port}", url.Trim()));
                return res is { } x ? Json(200, new { ok = true, name = x.Name, updated = x.Updated }) : Json(500, new { error = "not added" });
            }
        }
        return Json(404, new { error = "unknown call" });
    }

    private async Task<ProxyBridge.LocalResponse> PairAsync(string origin)
    {
        if (DateTime.UtcNow < _deniedUntil)
            return Json(429, new { error = "denied recently, try later" });
        if (!await _dialog.WaitAsync(0))
            return Json(409, new { error = "a request is already waiting for the user" });
        try
        {
            var ok = await OnUi(() => _askPair(origin));
            if (!ok)
            {
                _deniedUntil = DateTime.UtcNow.AddSeconds(30);
                return Json(403, new { error = "denied by user" });
            }
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            _settings.XSwiftPairings.RemoveAll(x => x.Origin == origin);
            _settings.XSwiftPairings.Add(new XSwiftPairing { Origin = origin, TokenSha256 = Sha(token), Added = DateTime.UtcNow });
            while (_settings.XSwiftPairings.Count > MaxPairings)
                _settings.XSwiftPairings.RemoveAt(0);
            _save();
            return Json(200, new { token });
        }
        finally { _dialog.Release(); }
    }

    private XSwiftPairing? FindPairing(string origin, string token)
    {
        if (token.Length != 64) return null;
        var h = Encoding.ASCII.GetBytes(Sha(token));
        return _settings.XSwiftPairings.FirstOrDefault(x => x.Origin == origin &&
            CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(x.TokenSha256 ?? ""), h));
    }

    private static bool IsExtensionOrigin(string o) =>
        System.Text.RegularExpressions.Regex.IsMatch(o, @"\A(chrome-extension://[a-p]{32}|moz-extension://[0-9a-f-]{36})\z");

    private static string Sha(string s) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(s))).ToLowerInvariant();

    private static Task<T> OnUi<T>(Func<T> f)
    {
        var d = System.Windows.Application.Current?.Dispatcher;
        return d is null ? Task.FromResult(f()) : d.InvokeAsync(f).Task;
    }

    private static ProxyBridge.LocalResponse Json(int status, object o) =>
        new(status, "application/json; charset=utf-8", JsonSerializer.Serialize(o));
}
