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

    // «Передать прокси» без браузера: прокси ждут, пока подключённый X Swift их заберёт (/xswift/api/pull).
    private readonly object _outLock = new();
    private List<(string Label, string Url, bool Active)> _outbox = new();
    private long _outSeq;
    private DateTime _outUntil;
    private readonly Dictionary<string, long> _pulled = new();   // TokenSha256 → seq, который уже забран
    /// <summary>Вызывается (не в UI-потоке), когда X Swift забрал прокси: сколько, и была ли это автосинхронизация.</summary>
    public Action<int, bool>? Delivered;
    /// <summary>Когда X Swift последний раз принял прокси (для строки в окне).</summary>
    public DateTime? LastSync { get; private set; }
    /// <summary>После нового подключения кнопкой (обновить манифест хоста Native Messaging).</summary>
    public Action? Paired;

    public bool HasPairings => _settings.XSwiftPairings.Count > 0;

    // Native Messaging (Services/NativeHost): токен этого запуска из nm.json; хост держит запрос wait.
    /// <summary>Токен для хоста Native Messaging (пишется в nm.json при старте моста).</summary>
    public string? NmToken { get; set; }
    private TaskCompletionSource _offered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTime _nmSeen;
    /// <summary>X Swift сейчас на связи через Native Messaging (его хост ждёт отправки).</summary>
    public bool NmActive => DateTime.UtcNow - _nmSeen < TimeSpan.FromSeconds(60);
    /// <summary>Есть кому передать прокси без страницы в браузере.</summary>
    public bool HasLink => HasPairings || NmActive;

    /// <summary>Кладёт прокси на отправку в X Swift (держатся 10 минут). Возвращает номер отправки.</summary>
    public long Offer(IEnumerable<(string Label, string Url, bool Active)> proxies)
    {
        lock (_outLock)
        {
            _outbox = proxies.ToList();
            _outUntil = DateTime.UtcNow.AddMinutes(10);
            ++_outSeq;
            Signal();
            return _outSeq;
        }
    }

    /// <summary>Профили изменились (вызывается при каждом сохранении настроек): будит ждущих X Swift
    /// с автосинхронизацией.</summary>
    public void Poke()
    {
        lock (_outLock) Signal();
    }

    // под _outLock
    private void Signal()
    {
        var t = _offered;
        _offered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        t.TrySetResult();
    }

    // Список профилей для автосинхронизации и его «версия» (имена + адреса, без статуса и пингов).
    private (List<(string Label, string Url, bool Active)> List, string Rev) Snapshot()
    {
        var active = _settings.ActiveProfileName;
        var list = _settings.Profiles
            .Where(p => ParsedProxy.Parse(p.ProxyUrl).IsSpecified)
            .Select(p => (p.Name, p.ProxyUrl, string.Equals(p.Name, active, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var rev = Sha(string.Join("\n", list.Select(x => x.Name + "\t" + x.ProxyUrl)))[..16];
        return (list, rev);
    }

    /// <summary>Забрал ли какой-нибудь X Swift отправку с этим номером.</summary>
    public bool WasPulled(long seq)
    {
        lock (_outLock) return _pulled.Values.Any(v => v >= seq);
    }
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
        if (r.Path == "/xswift/api/nm")
            return r.Method == "POST" ? await HandleNmAsync(r) : Json(405, new { ok = false });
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

            case ("POST", "/xswift/api/pull"):
            {
                if (paired is null) return Json(401, new { error = "not paired" });
                List<(string Label, string Url, bool Active)> items;
                long seq;
                lock (_outLock)
                {
                    var key = paired.TokenSha256 ?? "";
                    _pulled.TryGetValue(key, out var done);
                    if (_outSeq == 0 || done >= _outSeq || DateTime.UtcNow > _outUntil)
                        return Json(200, new { proxies = Array.Empty<object>() });
                    items = _outbox;
                    seq = _outSeq;
                    _pulled[key] = seq;
                }
                var k = paired.TokenSha256![..32];
                var list = items.Select(x => new
                {
                    label = x.Label,
                    token = XSwiftToken.Encrypt(XSwiftToken.FromUrl(x.Url, x.Label), k, withKey: false),
                    active = x.Active,
                }).ToList();
                Delivered?.Invoke(list.Count, false);
                LastSync = DateTime.Now;
                return Json(200, new { seq, proxies = list });
            }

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
                if (cfg.Scheme is not ("http" or "socks5"))
                    return Json(400, new { error = "unsupported proxy" });
                return await AddProxyAsync(cfg.Label, XSwiftToken.ToUrl(cfg));
            }
        }
        return Json(404, new { error = "unknown call" });
    }

    private async Task<ProxyBridge.LocalResponse> AddProxyAsync(string rawLabel, string url)
    {
        var label = new string((rawLabel ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (label.Length > 60) label = label[..60];
        var p = ParsedProxy.Parse(url);
        if (!p.IsSpecified || !(url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("socks5://", StringComparison.OrdinalIgnoreCase)))
            return Json(400, new { ok = false, error = "unsupported proxy" });
        if (p.Host is "127.0.0.1" or "localhost" && p.Port == _bridgePort())
            return Json(400, new { ok = false, error = "that is DroverSwitch's own bridge" });
        var res = await OnUi(() => _addProxy(label.Length > 0 ? label : $"{p.Host}:{p.Port}", url.Trim()));
        return res is { } x ? Json(200, new { ok = true, name = x.Name, updated = x.Updated }) : Json(500, new { ok = false, error = "not added" });
    }

    // ---- Native Messaging: запросы от хоста (Services/NativeHost). Расширение проверил браузер по манифесту хоста,
    // хост — по токену этого запуска из nm.json; подтверждать подключение не нужно. ----
    private async Task<ProxyBridge.LocalResponse> HandleNmAsync(ProxyBridge.LocalRequest r)
    {
        var tok = NmToken;
        if (tok is null || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(r.Header("X-Drover-Nm")), Encoding.ASCII.GetBytes(tok)))
            return Json(403, new { ok = false, error = "forbidden" });
        var origin = r.Header("X-Drover-Origin");
        if (!System.Text.RegularExpressions.Regex.IsMatch(origin, @"\A(chrome-extension://[a-p]{32}|moz:[A-Za-z0-9@._{}-]{1,80})\z"))
            return Json(403, new { ok = false, error = "bad origin" });
        JsonElement b;
        try { using var doc = JsonDocument.Parse(r.Body); b = doc.RootElement.Clone(); }
        catch { return Json(400, new { ok = false, error = "bad json" }); }
        string Str(string n) => b.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        long Num(string n) => b.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var x) ? x : 0;
        var key = "nm:" + origin;
        _nmSeen = DateTime.UtcNow;
        switch (Str("type"))
        {
            case "status":
                return Json(200, new
                {
                    ok = true, app = "DroverSwitch", version = Version, api = ApiVersion, paired = true, via = "nm",
                    bridge = $"http://127.0.0.1:{_bridgePort()}", active = _settings.ActiveProfileName, profiles = _settings.Profiles.Count,
                });

            case "wait":
            {
                var after = b.TryGetProperty("after", out var av) && av.TryGetInt64(out var a0) ? a0 : -1;
                var auto = b.TryGetProperty("autoSync", out var au) && au.ValueKind == JsonValueKind.True;
                var haveRev = Str("haveRev");
                for (var round = 0; round < 2; round++)
                {
                    Task signal;
                    lock (_outLock)
                    {
                        if (after < 0) after = _pulled.TryGetValue(key, out var d) ? d : 0;
                        if (_outSeq > after && DateTime.UtcNow <= _outUntil) return NmOffer();
                        signal = _offered.Task;
                    }
                    if (auto)
                    {
                        // Профили меняются в UI-потоке — читаем там же.
                        var (list, rev) = await OnUi(Snapshot);
                        var acked = await OnUi(() => _settings.XSwiftSynced.TryGetValue(origin, out var r0) ? r0 : "");
                        if (list.Count > 0 && rev != acked && rev != haveRev)
                            return Json(200, new
                            {
                                ok = true, seq = after, auto = true, rev,
                                proxies = list.Select(p => new { label = p.Label, url = p.Url, active = p.Active }).ToList(),
                            });
                    }
                    if (round == 1) break;
                    await Task.WhenAny(signal, Task.Delay(TimeSpan.FromSeconds(25)));
                    _nmSeen = DateTime.UtcNow;
                }
                return Json(200, new { ok = true, seq = after, proxies = Array.Empty<object>() });
            }

            case "ack":
            {
                var seq = Num("seq");
                var rev = Str("rev");
                var count = (int)Math.Clamp(Num("count"), 0, 1000);
                if (rev.Length is > 0 and <= 64)
                {
                    // автосинхронизация: запомнить, какую версию списка это расширение уже приняло
                    await OnUi(() => { _settings.XSwiftSynced[origin] = rev; _save(); return true; });
                    LastSync = DateTime.Now;
                    if (count > 0) Delivered?.Invoke(count, true);
                    return Json(200, new { ok = true });
                }
                lock (_outLock)
                {
                    if (seq <= 0 || seq > _outSeq) return Json(400, new { ok = false, error = "bad seq" });
                    if (_pulled.TryGetValue(key, out var d) && d >= seq) return Json(200, new { ok = true });
                    _pulled[key] = seq;
                }
                LastSync = DateTime.Now;
                Delivered?.Invoke(count, false);
                return Json(200, new { ok = true });
            }

            case "proxy":
                return await AddProxyAsync(Str("label"), Str("url"));
        }
        return Json(404, new { ok = false, error = "unknown call" });
    }

    // под _outLock
    private ProxyBridge.LocalResponse NmOffer() => Json(200, new
    {
        ok = true, seq = _outSeq,
        proxies = _outbox.Select(x => new { label = x.Label, url = x.Url, active = x.Active }).ToList(),
    });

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
            try { Paired?.Invoke(); } catch { }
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
