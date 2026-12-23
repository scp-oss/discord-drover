using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.IO;
using System.Net.Http;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using DroverSwitch.Models;
using DroverSwitch.Services;

namespace DroverSwitch.ViewModels;

/// <summary>
/// Owns the profile list, the periodic health-check/auto-switch loop, and every tray-popup command.
/// A couple of spots call into MessageBox directly instead of going through yet another indirection
/// layer - acceptable for an app this size, not worth a dialog-service abstraction.
/// </summary>
public class TrayViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _updateCheckTimer;
    private readonly DispatcherTimer _chromeRegionTimer;
    private int _consecutiveActiveFailures;
    private DateTime _lastAllOfflineNotification = DateTime.MinValue;
    private bool _droverJustAutoInstalled;
    private bool _droverJustUpgraded;
    private ProxyBridge? _bridge;

    /// <summary>Local bridge for proxies with a login (see <see cref="ProxyBridge"/>); if its port is taken,
    /// drover.ini gets the proxy URL as before.</summary>
    private void StartBridge()
    {
        for (var port = _settings.BridgePort; port < _settings.BridgePort + 10; port++)
        {
            try
            {
                var b = new ProxyBridge(port, TelegramUpstream) { LocalPage = XSwiftPage, LocalApi = r => XSwiftLinkInstance.HandleAsync(r)! };
                b.Start();
                _bridge = b;
                return;
            }
            catch { /* port busy - next */ }
        }
    }

    /// <summary>X Swift через Native Messaging (Services/NativeMessaging): браузер запускает этот же exe как хост,
    /// хост находит нас по nm.json (порт моста + токен этого запуска).</summary>
    private void SetupNativeMessaging()
    {
        if (_bridge is null) return;
        try
        {
            var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            XSwiftLinkInstance.NmToken = token;
            NativeMessaging.WriteIpc(_bridge.Port, token);
            NativeMessaging.Register(_settings.XSwiftPairings.Select(p => p.Origin));
        }
        catch { /* останется подключение кнопкой «Подключить» */ }
    }

    /// <summary>What goes into drover.ini for a profile: the bridge for a proxy with a login, the URL itself otherwise.</summary>
    private string IniProxyFor(ProxyProfile profile)
    {
        var p = ParsedProxy.Parse(profile.ProxyUrl);
        return p.IsSpecified && p.IsAuth && _bridge is not null ? _bridge.Url : profile.ProxyUrl;
    }
    private string? _downloadedSetupPath;
    private string? _pendingSetupUrl;
    private string? _pendingSetupTag;
    private Task<string?>? _downloadTask;

    public ObservableCollection<ProfileItemViewModel> Profiles { get; } = new();

    public event Action<ProfileStatus>? StatusChanged;
    public event Action<string>? NotificationRequested;
    public event Action<ProxyProfile?>? EditProfileRequested;
    public event Action? AddProfilesRequested;
    public event Action? RestartPromptRequested;
    /// <summary>TrayPopup shows the QR dialog for this LAN tg://socks link.</summary>
    public event Action<IReadOnlyList<TgWsService.LanCandidate>, string>? TgQrRequested;

    public RelayCommand ActivateProfileCommand { get; }
    public RelayCommand AddProfileCommand { get; }
    public RelayCommand RefreshNowCommand { get; }
    public RelayCommand StartDiscordCommand { get; }
    public RelayCommand CloseDiscordCommand { get; }
    public RelayCommand RestartDiscordCommand { get; }
    public RelayCommand UninstallCommand { get; }
    public RelayCommand ApplyUpdateCommand { get; }
    public RelayCommand CheckUpdatesNowCommand { get; }
    public RelayCommand ExitCommand { get; }
    public RelayCommand ShowTgQrCommand { get; }
    public RelayCommand AddToTelegramCommand { get; }
    public RelayCommand SelectBrowserCommand { get; }
    public RelayCommand OpenXSwiftStoreCommand { get; }

    /// <summary>Installed browsers for the X Swift block; the default one first and pre-selected.</summary>
    public ObservableCollection<BrowserItemViewModel> Browsers { get; } = new();
    public RelayCommand SendProxyToXSwiftCommand { get; }

    public TrayViewModel()
    {
        var isFirstRun = !SettingsStore.Exists();
        _settings = SettingsStore.Load();
        StartBridge();
        SetupNativeMessaging();
        EnsureDroverInstalledEverywhere();
        if (isFirstRun)
            ImportExistingDroverIniProxyIfAny();
        RebuildProfilesCollection();
        Save();

        ActivateProfileCommand = new RelayCommand(p =>
        {
            if (p is ProfileItemViewModel item)
                ActivateInternal(item, notifyAuto: false);
        });
        AddProfileCommand = new RelayCommand(_ => AddProfilesRequested?.Invoke());
        RefreshNowCommand = new RelayCommand(async _ => await RunCheckCycleAsync());
        StartDiscordCommand = new RelayCommand(_ => StartDiscord());
        CloseDiscordCommand = new RelayCommand(_ => CloseDiscord());
        RestartDiscordCommand = new RelayCommand(_ => RestartDiscord());
        ClearDiscordCacheCommand = new RelayCommand(async _ => await ClearDiscordCacheAsync());
        UninstallCommand = new RelayCommand(_ => UninstallEverything());
        ApplyUpdateCommand = new RelayCommand(_ => ApplyUpdate());
        CheckUpdatesNowCommand = new RelayCommand(async _ => await CheckUpdatesNowAsync());
        ExitCommand = new RelayCommand(_ => Application.Current.Shutdown());
        RestartSelfCommand = new RelayCommand(_ => RestartSelf());
        ShowTgQrCommand = new RelayCommand(_ => ShowTgQr());
        AddToTelegramCommand = new RelayCommand(_ => AddToTelegram());
        SelectBrowserCommand = new RelayCommand(p =>
        {
            if (p is BrowserItemViewModel b)
                foreach (var x in Browsers) x.IsSelected = ReferenceEquals(x, b);
        });
        OpenXSwiftStoreCommand = new RelayCommand(_ => OpenXSwiftStore());
        SendProxyToXSwiftCommand = new RelayCommand(_ => SendProxyToXSwift());
        if (_settings.XSwiftEnabled)
            RefreshBrowsers();
        TgWsService.StateChanged += () => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            OnPropertyChanged(nameof(TgWsStatusText));
            OnPropertyChanged(nameof(TgWsRunning));
        });
        // Wi-Fi switched, cable plugged, DHCP renewed - the "в сети <ip>" part of the status follows
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += (_, _) =>
            Application.Current?.Dispatcher.BeginInvoke(() => OnPropertyChanged(nameof(TgWsStatusText)));

        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(Math.Max(5, _settings.CheckIntervalSeconds)),
        };
        _timer.Tick += async (_, _) => { OnPropertyChanged(nameof(XSwiftSubtitle)); await RunCheckCycleAsync(); };

        // Separate, much less frequent timer - checking GitHub every 20s alongside the proxy
        // health loop would be pointless and could trip API rate limits on a long-running session.
        // Like Discord itself: look for a new release every 30 s (cheap - see UpdateChecker's ETag caching).
        _updateCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _updateCheckTimer.Tick += async (_, _) => await CheckForUpdatesAsync(isStartupCheck: false);

        // Gemini in Chrome: re-apply the region after Chrome updates (only while Chrome is closed).
        _chromeRegionTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
        _chromeRegionTimer.Tick += async (_, _) => await MaintainChromeRegionAsync();
        _chromeRegionTimer.Start();
        _ = MaintainChromeRegionAsync();
    }

    public void Start()
    {
        // A tray app has no visible window at all, so a manual launch gives zero confirmation it
        // actually started - say so once. Skipped for an autostart launch (Windows itself starting
        // it silently at login is the expected, unremarkable case).
        if (!AutostartService.IsAutostartLaunch(Environment.GetCommandLineArgs()))
            NotificationRequested?.Invoke("Drover Switch запущен — ищите его значок в трее.");

        if (_droverJustAutoInstalled)
            NotificationRequested?.Invoke("Drover Switch установлен автоматически.");
        if (_droverJustUpgraded)
            NotifyDroverUpdated();

        _timer.Start();
        _ = RunCheckCycleAsync();

        _updateCheckTimer.Start();
        _ = CheckForUpdatesAsync(isStartupCheck: true);

        if (_settings.TgWsEnabled)
            _ = EnableTgWsAsync(userAction: false);
    }

    // ---------------------------------------------------------------- X Swift (browser extension)

    // Store pages: search until the listings are public - then put the item URLs here.
    private const string XSwiftChromeStoreUrl = "https://chromewebstore.google.com/search/X%20Swift";
    private const string XSwiftFirefoxStoreUrl = "https://addons.mozilla.org/firefox/search/?q=X%20Swift";

    public bool XSwiftEnabled
    {
        get => _settings.XSwiftEnabled;
        set
        {
            if (_settings.XSwiftEnabled == value)
                return;
            _settings.XSwiftEnabled = value;
            Save();
            if (value)
                RefreshBrowsers();
            OnPropertyChanged();
        }
    }

    private void RefreshBrowsers()
    {
        var selected = Browsers.FirstOrDefault(b => b.IsSelected)?.Browser.ExePath;
        Browsers.Clear();
        List<InstalledBrowser> found;
        try { found = BrowserLocator.Find(); }
        catch { found = new(); }
        foreach (var b in found)
            Browsers.Add(new BrowserItemViewModel(b));
        var pick = Browsers.FirstOrDefault(b => string.Equals(b.Browser.ExePath, selected, StringComparison.OrdinalIgnoreCase))
                   ?? Browsers.FirstOrDefault(b => b.Browser.IsDefault)
                   ?? Browsers.FirstOrDefault();
        if (pick is not null)
            pick.IsSelected = true;
    }

    private InstalledBrowser? SelectedBrowser => Browsers.FirstOrDefault(b => b.IsSelected)?.Browser;

    // ---------------------------------------------------------------- Gemini in Chrome (region)

    public bool ChromeGeminiEnabled
    {
        get => _settings.ChromeGeminiRegion;
        set
        {
            if (_settings.ChromeGeminiRegion == value)
                return;
            _settings.ChromeGeminiRegion = value;
            Save();
            OnPropertyChanged();
            _ = MaintainChromeRegionAsync();
            if (ChromeRegion.IsRunning())
                NotificationRequested?.Invoke(value
                    ? "Регион Chrome сменится на США, когда Chrome будет закрыт (или нажмите «Передать прокси» — Chrome перезапустится)."
                    : "Регион Chrome вернётся, когда Chrome будет закрыт.");
        }
    }

    private int _chromeRegionBusy;
    private async Task MaintainChromeRegionAsync()
    {
        if (System.Threading.Interlocked.Exchange(ref _chromeRegionBusy, 1) == 1) return;
        try
        {
            if (!_settings.ChromeGeminiRegion && !_settings.ChromeRegionSaved) return;
            if (await Task.Run(() => ChromeRegion.Maintain(_settings)))
                Save();
        }
        catch { /* best effort */ }
        finally { System.Threading.Interlocked.Exchange(ref _chromeRegionBusy, 0); }
    }

    /// <summary>Closes Chrome normally, sets the region, starts Chrome again with the last session and the page.</summary>
    private async Task RestartChromeWithRegionAsync(string url)
    {
        var closed = await ChromeRegion.CloseAsync(TimeSpan.FromSeconds(20));
        if (!closed)
        {
            MessageBox.Show("Chrome не закрылся полностью — похоже, он работает в фоне (значок в трее). " +
                            "Закройте его через «Выход» и нажмите «Передать прокси» ещё раз.", "Gemini в Chrome",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await MaintainChromeRegionAsync();
        ChromeRegion.Start(url);
    }

    /// <summary>X Swift's store page in the selected browser: Firefox Add-ons for Firefox and its forks,
    /// Chrome Web Store for Chromium browsers (Edge, Chrome, Brave, Yandex, Opera, Vivaldi …).</summary>
    private void OpenXSwiftStore()
    {
        var b = SelectedBrowser;
        if (b is null)
        {
            OpenUrl(XSwiftChromeStoreUrl);
            return;
        }
        b.Open(b.IsGecko ? XSwiftFirefoxStoreUrl : XSwiftChromeStoreUrl);
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { /* no browser registered */ }
    }

    // One-time code for the hand-off page: the page carries proxy logins/passwords, so it is served once,
    // for 2 minutes after the button was pressed - another local process can't just read it off the bridge.
    private readonly object _xswiftLock = new();
    private string? _xswiftNonce;
    private DateTime _xswiftNonceUntil;

    /// <summary>Hands DroverSwitch's proxies to X Swift as plain configurations (scheme, host, port, login,
    /// password): opens the bridge's local page in the selected browser; X Swift's content script reads
    /// &lt;meta name="xswift-handoff"&gt; there, asks the user and adds the profiles.</summary>
    private void SendProxyToXSwift()
    {
        if (_bridge is null)
        {
            MessageBox.Show("Локальный мост DroverSwitch не запущен — страницу передачи открыть нечем.", "X Swift",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!_settings.Profiles.Any(p => ParsedProxy.Parse(p.ProxyUrl).IsSpecified))
        {
            MessageBox.Show("В DroverSwitch нет прокси — передавать нечего.", "X Swift",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        // X Swift уже подключён («Подключить» в его настройках) — страница в браузере не нужна:
        // прокси ждут здесь, X Swift забирает их сам (раз в 30 с и при открытии своего окна).
        if (XSwiftLinkInstance.HasLink && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            var activeName = _settings.ActiveProfileName;
            var items = _settings.Profiles
                .Where(p => ParsedProxy.Parse(p.ProxyUrl).IsSpecified)
                .Select(p => (p.Name, p.ProxyUrl, string.Equals(p.Name, activeName, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            var instant = XSwiftLinkInstance.NmActive;
            var seq = XSwiftLinkInstance.Offer(items);
            if (!instant) NotificationRequested?.Invoke($"Прокси ({items.Count}) ждут X Swift — он заберёт их в течение 30 с " +
                                          "(сразу — если открыть окно X Swift). Shift+«Передать прокси» — старый способ, через страницу.");
            if (_settings.ChromeGeminiRegion && SelectedBrowser is { } gb && ChromeRegion.IsGoogleChrome(gb.ExePath) &&
                !ChromeRegion.IsApplied() && !ChromeRegion.IsRunning())
                _ = MaintainChromeRegionAsync();
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(75));
                if (!XSwiftLinkInstance.WasPulled(seq))
                    Application.Current?.Dispatcher.BeginInvoke(() => NotificationRequested?.Invoke(
                        "X Swift пока не забрал прокси — откройте браузер с X Swift (подождут 10 минут) " +
                        "или Shift+«Передать прокси», чтобы передать через страницу."));
            });
            return;
        }
        string nonce;
        lock (_xswiftLock)
        {
            nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            _xswiftNonce = nonce;
            _xswiftNonceUntil = DateTime.UtcNow.AddMinutes(2);
        }
        var url = _bridge.Url + "/xswift?n=" + nonce;
        if (_settings.ChromeGeminiRegion && SelectedBrowser is { } cb && ChromeRegion.IsGoogleChrome(cb.ExePath) && !ChromeRegion.IsApplied())
        {
            if (ChromeRegion.IsRunning())
            {
                var r = MessageBox.Show("Чтобы в Chrome появилась кнопка Gemini, DroverSwitch сменит регион Chrome на США. " +
                                        "Для этого Chrome нужно перезапустить — открытые вкладки восстановятся.\n\nПерезапустить Chrome сейчас?",
                    "Gemini в Chrome", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (r == MessageBoxResult.Yes)
                {
                    _ = RestartChromeWithRegionAsync(url);
                    return;
                }
            }
            else
            {
                _ = MaintainChromeRegionAsync().ContinueWith(_ => Application.Current?.Dispatcher.BeginInvoke(() => cb.Open(url)));
                return;
            }
        }
        if (SelectedBrowser is { } b) b.Open(url); else OpenUrl(url);
    }

    // ---- "Синк с X Swift": the extension's calls to /xswift/api (Services/XSwiftLink, docs/xswift-link.md) ----
    private XSwiftLink? _xswiftLink;
    private XSwiftLink XSwiftLinkInstance => _xswiftLink ??= new XSwiftLink(_settings, Save, () => _bridge?.Port ?? _settings.BridgePort,
        AskXSwiftPair, AddOrUpdateFromXSwift)
    {
        Delivered = (n, auto) => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            NotificationRequested?.Invoke(auto ? $"X Swift получил прокси из DroverSwitch ({n})." : $"X Swift принял прокси ({n}).");
            OnPropertyChanged(nameof(XSwiftSubtitle));
        }),
        Paired = () => NativeMessaging.Register(_settings.XSwiftPairings.Select(p => p.Origin)),
    };

    private bool AskXSwiftPair(string origin)
    {
        var browser = origin.StartsWith("moz-", StringComparison.Ordinal) ? "Firefox / Zen" : "Chrome / Edge / Яндекс";
        var r = MessageBox.Show(
            $"Расширение X Swift ({browser}) просит подключиться к DroverSwitch.\n\n" +
            "После разрешения оно сможет:\n" +
            $" • брать выход DroverSwitch — мост 127.0.0.1:{_bridge?.Port ?? _settings.BridgePort} (активный профиль);\n" +
            " • отправлять сюда свои прокси (добавляются профилями).\n\n" +
            "Если вы не нажимали «Подключить» в X Swift — нажмите «Нет».\n\nРазрешить?",
            "X Swift → DroverSwitch", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No,
            MessageBoxOptions.DefaultDesktopOnly);
        if (r != MessageBoxResult.Yes)
            return false;
        if (!XSwiftEnabled)
            XSwiftEnabled = true;
        NotificationRequested?.Invoke("X Swift подключён к DroverSwitch.");
        return true;
    }

    /// <summary>A proxy sent from X Swift: same host:port as an existing profile → its URL is updated (name kept),
    /// otherwise a new profile (name auto-suffixed on a clash).</summary>
    private (string Name, bool Updated)? AddOrUpdateFromXSwift(string label, string url)
    {
        var p = ParsedProxy.Parse(url);
        var existing = _settings.Profiles.FirstOrDefault(x =>
        {
            var q = ParsedProxy.Parse(x.ProxyUrl);
            return q.IsSpecified && q.Host.Equals(p.Host, StringComparison.OrdinalIgnoreCase) && q.Port == p.Port;
        });
        string name;
        if (existing is not null)
        {
            existing.ProxyUrl = url;
            name = existing.Name;
            if (string.Equals(_settings.ActiveProfileName, name, StringComparison.OrdinalIgnoreCase))
                _ = RunCheckCycleAsync();
            RebuildProfilesCollection();
            Save();
        }
        else
        {
            name = label;
            var suffix = 2;
            while (_settings.Profiles.Any(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                name = $"{label} ({suffix++})";
            AddProfiles(new[] { new ProxyProfile { Name = name, ProxyUrl = url } });
        }
        NotificationRequested?.Invoke(existing is not null ? $"X Swift обновил прокси «{name}»." : $"X Swift добавил прокси «{name}».");
        return (name, existing is not null);
    }

    private string? XSwiftPage(string path)
    {
        if (!_settings.XSwiftEnabled || !(path == "/xswift" || path.StartsWith("/xswift?", StringComparison.Ordinal)))
            return null;
        var i = path.IndexOf("n=", StringComparison.Ordinal);
        var given = i < 0 ? "" : new string(path[(i + 2)..].TakeWhile(char.IsLetterOrDigit).ToArray());
        bool ok;
        lock (_xswiftLock)
        {
            ok = _xswiftNonce is not null && DateTime.UtcNow <= _xswiftNonceUntil &&
                 System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                     System.Text.Encoding.ASCII.GetBytes(given), System.Text.Encoding.ASCII.GetBytes(_xswiftNonce));
            if (ok)
                _xswiftNonce = null; // one use
        }
        const string head = "<!doctype html><html lang=\"ru\"><head><meta charset=\"utf-8\"><title>DroverSwitch → X Swift</title>";
        const string style = "<style>body{font:15px system-ui,sans-serif;background:#111827;color:#e5e7eb;display:grid;place-items:center;min-height:90vh}" +
                             "main{max-width:540px;padding:28px;border-radius:14px;background:#1f2937}a{color:#8fb0ff}</style></head>";
        var stores = $"Установить X Swift: <a href=\"{XSwiftChromeStoreUrl}\">Chrome</a> · <a href=\"{XSwiftFirefoxStoreUrl}\">Firefox</a>.";
        if (!ok)
            return head + style + "<body><main><h2>Ссылка устарела</h2><p>Эта страница открывается один раз. " +
                   "Нажмите «Передать прокси» в DroverSwitch ещё раз.</p></main></body></html>";

        var active = _settings.ActiveProfileName;
        var proxies = _settings.Profiles
            .Where(p => ParsedProxy.Parse(p.ProxyUrl).IsSpecified)
            .OrderByDescending(p => string.Equals(p.Name, active, StringComparison.OrdinalIgnoreCase))
            .Select(p =>
            {
                // в зашифрованном виде — токен X Swift (key::iv:data), host:port открыто только для подписи
                var pp = ParsedProxy.Parse(p.ProxyUrl);
                return new
                {
                    label = p.Name,
                    hp = $"{pp.Host}:{pp.Port}",
                    token = XSwiftToken.Encrypt(XSwiftToken.FromUrl(p.ProxyUrl, p.Name), XSwiftToken.RandomKey(), withKey: true),
                    active = string.Equals(p.Name, active, StringComparison.OrdinalIgnoreCase),
                };
            })
            .ToList();
        var payload = System.Text.Json.JsonSerializer.Serialize(new { v = 3, source = "DroverSwitch", proxies });
        var attr = System.Net.WebUtility.HtmlEncode(payload);
        return head + $"<meta name=\"xswift-handoff\" content=\"{attr}\">" + style +
               "<body><main><h2>Передача прокси в X Swift</h2>" +
               $"<p id=\"s\">X Swift должен спросить, добавить ли прокси из DroverSwitch ({proxies.Count}).</p>" +
               "<p>Если ничего не появилось — X Swift не установлен в этом браузере или его версия ещё не умеет принимать прокси от DroverSwitch. " +
               stores + "</p>" +
               "<p>Прокси передаются зашифрованными токенами X Swift — дальше X Swift работает с ними сам, без DroverSwitch.</p>" +
               "</main></body></html>";
    }

    // ---------------------------------------------------------------- Telegram WS proxy

    /// <summary>Toggle: runs the Telegram proxy (through the active DroverSwitch proxy); when on, the popup shows "QR для телефона" and
    /// "Добавить в Telegram" at the top.</summary>
    public bool TgWsEnabled
    {
        get => _settings.TgWsEnabled;
        set
        {
            if (_settings.TgWsEnabled == value)
                return;
            _settings.TgWsEnabled = value;
            Save();
            if (value) _ = EnableTgWsAsync(userAction: true); else TgWsService.Stop();
            if (!value)
                foreach (var p in Profiles) p.TgReachable = false;
            else
                _ = RunCheckCycleAsync(); // show the Telegram marks right away
            OnPropertyChanged();
            OnPropertyChanged(nameof(TgWsStatusText));
        }
    }

    public bool TgWsRunning => TgWsService.IsRunning;

    public string TgWsStatusText =>
        !TgWsEnabled ? "Выключено"
        : TgWsService.LastError is { } err ? $"Ошибка: {err}"
        : TgWsService.IsRunning ? $"Работает · порт {_settings.TgWsPort}" + (TgWsService.LanAddress() is { } ip ? $" · в сети {ip}" : "")
        : "Запускается…";

    /// <summary>Before the proxy first listens, make sure phones can get through Windows Firewall: if our
    /// rule is missing, one UAC prompt adds it (this also keeps Windows' own "allow access" prompt away).
    /// Asked every time the user turns the toggle on; at app start only once (settings
    /// TgWsFirewallAsked), so declining doesn't bring UAC back on every login - the QR dialog keeps
    /// a "Разрешить в брандмауэре" button for later.</summary>
    private async Task EnableTgWsAsync(bool userAction)
    {
        if ((userAction || !_settings.TgWsFirewallAsked) && !await Task.Run(TgWsService.FirewallRuleExists))
        {
            _settings.TgWsFirewallAsked = true;
            Save();
            await Task.Run(TgWsService.AllowInFirewall);
        }
        if (_settings.TgWsEnabled)
            StartTgWs();
    }

    private void StartTgWs()
    {
        TgWsService.PreferredLanIp = _settings.TgWsLanIp;
        if (string.IsNullOrEmpty(_settings.TgWsSecret))
        {
            _settings.TgWsSecret = TgWsService.NewSecret();
            Save();
        }
        TgWsService.Start(_settings.TgWsPort, _settings.TgWsSecret!, TelegramUpstream);
    }

    /// <summary>Called by the Telegram proxy (background threads) for every new connection: the active profile's
    /// proxy, read fresh so a switch or failover applies to the next connection; null = direct.</summary>
    private ParsedProxy? TelegramUpstream()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var name = _settings.ActiveProfileName;
                var url = _settings.Profiles.ToArray()
                    .FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.ProxyUrl;
                var parsed = ParsedProxy.Parse(url);
                return parsed.IsSpecified ? parsed : null;
            }
            catch (InvalidOperationException) { /* list changed under us - read again */ }
        }
        return null;
    }

    private void ShowTgQr()
    {
        var candidates = TgWsService.LanCandidates();
        var ip = TgWsService.LanAddress();
        if (candidates.Count == 0 || ip is null)
        {
            MessageBox.Show("Не найдено подключение к локальной сети (Wi-Fi/Ethernet) — телефону не к чему подключаться.",
                "Telegram", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        TgQrRequested?.Invoke(candidates, ip);
    }

    /// <summary>The user picked another network in the QR dialog: remember it for the QR and status line.</summary>
    public void SetTgLanIp(string ip)
    {
        TgWsService.PreferredLanIp = ip;
        _settings.TgWsLanIp = ip;
        Save();
        OnPropertyChanged(nameof(TgWsStatusText));
    }

    /// <summary>tg://socks for Telegram Desktop on this PC - with the PC's LAN address (same proxy as on the
    /// phones), 127.0.0.1 only when there's no LAN.</summary>
    private void AddToTelegram()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(TgWsService.DesktopLink) { UseShellExecute = true });
        }
        catch
        {
            MessageBox.Show("Не удалось открыть ссылку tg://socks — установлен ли Telegram Desktop?\n\n" + TgWsService.DesktopLink,
                "Telegram", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public bool AutoModeEnabled
    {
        get => _settings.AutoModeEnabled;
        set
        {
            if (_settings.AutoModeEnabled == value)
                return;
            _settings.AutoModeEnabled = value;
            _consecutiveActiveFailures = 0;
            Save();
            OnPropertyChanged();
        }
    }

    /// <summary>Off by default - only ever turned on if the user flips it themselves.</summary>
    public bool StartWithWindows
    {
        get => _settings.StartWithWindows;
        set
        {
            if (_settings.StartWithWindows == value)
                return;
            _settings.StartWithWindows = value;
            AutostartService.SetEnabled(value);
            Save();
            OnPropertyChanged();
        }
    }

    private bool _isChecking;
    public bool IsChecking
    {
        get => _isChecking;
        private set
        {
            if (_isChecking == value)
                return;
            _isChecking = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsNotChecking));
        }
    }

    public bool IsNotChecking => !IsChecking;

    private bool _isDiscordRunning;
    public bool IsDiscordRunning
    {
        get => _isDiscordRunning;
        private set
        {
            if (_isDiscordRunning == value)
                return;
            _isDiscordRunning = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsDiscordNotRunning));
            OnPropertyChanged(nameof(StatusHint));
            OnPropertyChanged(nameof(DiscordStatusText));
            RefreshDiscordEdition();
        }
    }

    private string? _discordEdition = DiscordEdition.Detect(running: false);
    /// <summary>"Phoenix" / "Classic" badge next to the Discord title: how the running Discord was launched,
    /// or which launcher is installed while it is closed.</summary>
    public string? DiscordEditionText => _discordEdition;
    public bool HasDiscordEdition => _discordEdition is not null;
    public bool IsDiscordPhoenix => _discordEdition == DiscordEdition.Phoenix;
    public string DiscordEditionHint => _discordEdition is null ? "" :
        (IsDiscordRunning ? "Запущен через " : "Установлен: ") +
        (IsDiscordPhoenix ? "новый лаунчер Phoenix (Discord 2.x)" : "классический лаунчер (Update.exe)");

    private void RefreshDiscordEdition()
    {
        var edition = DiscordEdition.Detect(IsDiscordRunning);
        // Phoenix starts the app a moment after its own process; until a process is visible keep the last answer.
        if (edition is null && IsDiscordRunning)
            return;
        _discordEdition = edition;
        OnPropertyChanged(nameof(DiscordEditionText));
        OnPropertyChanged(nameof(HasDiscordEdition));
        OnPropertyChanged(nameof(IsDiscordPhoenix));
        OnPropertyChanged(nameof(DiscordEditionHint));
    }

    /// <summary>Just the negation, for XAML visibility bindings - the popup shows either the single
    /// "Запустить" button or the "Перезапустить"/"Закрыть" pair, never both.</summary>
    public bool IsDiscordNotRunning => !IsDiscordRunning;

    public string StatusHint => IsDiscordRunning
        ? "Discord запущен — новый прокси применится после перезапуска."
        : "Изменения применяются при следующем запуске Discord.";

    public string DiscordStatusText => (IsDiscordRunning ? "Запущен" : "Закрыт") + DiscordVersionSuffix();

    /// <summary>" · 1.0.9273": newest app-* version (Phoenix/Classic is the separate badge).</summary>
    private static string DiscordVersionSuffix()
    {
        try
        {
            var dirs = DiscordLocator.FindDiscordDirs();
            var app = dirs.Select(d => Path.GetFileName(d.TrimEnd('\\', '/')))
                .Where(n => n.StartsWith("app-", StringComparison.OrdinalIgnoreCase))
                .Select(n => n[4..])
                .OrderByDescending(v => Version.TryParse(v, out var x) ? x : new Version(0, 0))
                .FirstOrDefault();
            return app is null ? "" : $" · {app}";
        }
        catch
        {
            return "";
        }
    }

    private bool _updateAvailable;
    public bool UpdateAvailable
    {
        get => _updateAvailable;
        private set
        {
            if (_updateAvailable == value)
                return;
            _updateAvailable = value;
            OnPropertyChanged();
        }
    }

    private string? _latestVersionTag;
    public string? LatestVersionTag
    {
        get => _latestVersionTag;
        private set
        {
            if (_latestVersionTag == value)
                return;
            _latestVersionTag = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(UpdateBannerText));
        }
    }

    // null = idle; 0..100 = downloading; -1 = the last download failed
    private int? _updateProgress;
    private int? UpdateProgress
    {
        get => _updateProgress;
        set
        {
            if (_updateProgress == value)
                return;
            _updateProgress = value;
            OnPropertyChanged(nameof(UpdateBannerText));
        }
    }

    private bool _installAfterDownload;

    public string UpdateBannerText
    {
        get
        {
            var v = (LatestVersionTag ?? "").Replace("drover-switch-v", "");
            return UpdateProgress switch
            {
                -1 => $"Не удалось скачать {v} — нажмите, чтобы повторить",
                int pct when _installAfterDownload => $"Скачиваю {v}… {pct}% — установится сам",
                _ => $"Доступна новая версия {v} — нажмите, чтобы установить",
            };
        }
    }

    /// <summary>Always-visible "which one is actually active" line - independent of whether the
    /// row highlighting itself is noticeable, so it's never ambiguous which proxy is in drover.ini.</summary>
    public string ActiveProfileDisplay => _settings.ActiveProfileName is { Length: > 0 } name
        ? $"Активен: {name}"
        : "Активный профиль не выбран";

    /// <summary>Presentation-only flag for the status dot next to <see cref="ActiveProfileDisplay"/> -
    /// doesn't change any stored state, just lets the UI color the dot without re-parsing the text.</summary>
    public bool HasActiveProfile => !string.IsNullOrEmpty(_settings.ActiveProfileName);

    private void SetActiveProfileName(string? name)
    {
        _settings.ActiveProfileName = name;
        OnPropertyChanged(nameof(ActiveProfileDisplay));
        OnPropertyChanged(nameof(HasActiveProfile));
    }

    /// <summary>Called by the bulk-add dialog, one or many at once. A name collision with an
    /// existing profile (or another entry in the same batch) gets auto-suffixed "(2)", "(3)", ...
    /// rather than rejecting the whole batch over one clash.</summary>
    public void AddProfiles(IEnumerable<ProxyProfile> profiles)
    {
        var addedAny = false;
        var addedNames = new List<string>();

        foreach (var profile in profiles)
        {
            var name = profile.Name;
            var suffix = 2;
            while (_settings.Profiles.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                name = $"{profile.Name} ({suffix++})";

            _settings.Profiles.Add(new ProxyProfile { Name = name, ProxyUrl = profile.ProxyUrl });
            addedNames.Add(name);
            addedAny = true;
        }

        if (!addedAny)
            return;

        RebuildProfilesCollection();
        Save();
        _ = RunCheckCycleAsync();
        _ = AutoActivateFirstReachableIfNoneActiveAsync(addedNames);
    }

    /// <summary>Called by the dialog. <paramref name="originalName"/> is null when adding a brand-new profile.</summary>
    public void AddOrUpdateProfile(ProxyProfile profile, string? originalName)
    {
        var isRename = originalName is not null &&
                        !originalName.Equals(profile.Name, StringComparison.OrdinalIgnoreCase);
        var nameTaken = _settings.Profiles.Any(p =>
            p.Name.Equals(profile.Name, StringComparison.OrdinalIgnoreCase) &&
            !p.Name.Equals(originalName, StringComparison.OrdinalIgnoreCase));

        if ((originalName is null || isRename) && nameTaken)
        {
            MessageBox.Show($"Конфиг с именем «{profile.Name}» уже существует.", "Drover Switch",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var isNewProfile = originalName is null;

        if (isNewProfile)
        {
            _settings.Profiles.Add(profile);
        }
        else
        {
            var existing = _settings.Profiles.FirstOrDefault(p =>
                p.Name.Equals(originalName, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.Name = profile.Name;
                existing.ProxyUrl = profile.ProxyUrl;
            }

            if (_settings.ActiveProfileName?.Equals(originalName, StringComparison.OrdinalIgnoreCase) == true)
                SetActiveProfileName(profile.Name);
        }

        RebuildProfilesCollection();
        Save();
        _ = RunCheckCycleAsync();

        if (isNewProfile)
            _ = AutoActivateFirstReachableIfNoneActiveAsync(new List<string> { profile.Name });
    }

    /// <summary>If nothing is active yet (first-ever add, or every profile got removed), picks the
    /// first of the just-added profiles that's actually reachable and activates it - so adding
    /// configs doesn't leave drover.ini on "direct" indefinitely until the user picks one by hand.
    /// Skips silently if none of them are reachable, or if something else already set an active
    /// profile by the time a check comes back.</summary>
    private async Task AutoActivateFirstReachableIfNoneActiveAsync(List<string> addedNames)
    {
        if (!string.IsNullOrEmpty(_settings.ActiveProfileName))
            return;

        foreach (var name in addedNames)
        {
            var item = Profiles.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (item is null)
                continue;

            var (reachable, _) = await ProxyHealthChecker.CheckAsync(item.ProxyUrl);
            if (!reachable || !string.IsNullOrEmpty(_settings.ActiveProfileName))
                continue;

            ActivateInternal(item, notifyAuto: true);
            return;
        }
    }

    private void RemoveProfile(ProfileItemViewModel item)
    {
        if (MessageBox.Show($"Удалить прокси «{item.Name}»?", "Drover Switch",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        _settings.Profiles.RemoveAll(p => p.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase));
        if (_settings.ActiveProfileName?.Equals(item.Name, StringComparison.OrdinalIgnoreCase) == true)
            SetActiveProfileName(null);

        RebuildProfilesCollection();
        Save();
    }

    /// <summary>The Discord status card has one button whose action depends on current state -
    /// close it if it's running, launch it if it isn't - instead of a single "restart" action.</summary>
    private void CloseDiscord()
    {
        var running = DiscordLocator.GetRunningDiscordProcesses().ToList();
        if (running.Count == 0)
            return;

        var confirm = MessageBox.Show(
            "Закрыть Discord?",
            "Drover Switch",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
            return;

        KillDiscordProcesses(running);

        // The periodic health-check loop would catch this within ~20s anyway, but updating right
        // away is what actually fixes "the button didn't change" - no reason to make the user wait
        // out a poll interval to see a state they just caused themselves.
        IsDiscordRunning = DiscordLocator.IsAnyDiscordRunning();
    }

    public RelayCommand ClearDiscordCacheCommand { get; }
    public RelayCommand RestartSelfCommand { get; }

    public const string RestartArg = "--restart";

    /// <summary>Tray menu "Перезапустить Drover Switch": starts a new copy with --restart (it waits until
    /// this one has released the single-instance lock and the bridge port) and exits.</summary>
    private void RestartSelf()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
            return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, RestartArg) { UseShellExecute = false });
        }
        catch
        {
            MessageBox.Show("Не удалось перезапустить Drover Switch.", "Drover Switch", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        Application.Current.Shutdown();
    }

    /// <summary>♻ in the Discord card: closes Discord, deletes its Chromium caches (login and settings stay),
    /// starts it again if it was running.</summary>
    private async Task ClearDiscordCacheAsync()
    {
        var dirs = DiscordLocator.CacheDirs();
        long Size(string d)
        {
            try { return new DirectoryInfo(d).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); }
            catch { return 0; }
        }
        var before = await Task.Run(() => dirs.Sum(Size));
        if (dirs.Count == 0 || before == 0)
        {
            NotificationRequested?.Invoke("Кеш Discord уже пуст.");
            return;
        }
        var running = DiscordLocator.GetRunningDiscordProcesses().ToList();
        string? exePath = null;
        try { exePath = running.FirstOrDefault()?.MainModule?.FileName; } catch { }
        if (MessageBox.Show(
                $"Очистить кеш Discord ({before / 1048576.0:N0} МБ)?" +
                (running.Count > 0 ? "\n\nDiscord будет закрыт и запущен снова." : "") +
                "\n\nВход и настройки Discord останутся.",
                "Drover Switch", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        if (running.Count > 0)
        {
            await Task.Run(DiscordLocator.KillAll);
            await Task.Delay(500); // let the last handles go
        }
        var left = await Task.Run(() =>
        {
            foreach (var d in dirs)
            {
                try { Directory.Delete(d, recursive: true); }
                catch { /* a file still held - whatever is left is counted below */ }
            }
            return dirs.Where(Directory.Exists).Sum(Size);
        });
        IsDiscordRunning = DiscordLocator.IsAnyDiscordRunning();
        if (running.Count > 0 && !string.IsNullOrEmpty(exePath) && File.Exists(exePath))
        {
            try { DiscordLocator.Launch(exePath, rightAfterKill: true); } catch { }
            await Task.Delay(1500);
            IsDiscordRunning = DiscordLocator.IsAnyDiscordRunning();
        }
        NotificationRequested?.Invoke($"Кеш Discord очищен: освобождено {(before - left) / 1048576.0:N0} МБ.");
    }

    private void StartDiscord()
    {
        if (TryStartDiscord())
            IsDiscordRunning = DiscordLocator.IsAnyDiscordRunning();
    }

    /// <summary><paramref name="skipConfirm"/> is for when the caller already asked (the
    /// post-switch restart prompt) - avoids asking the user to confirm the same restart twice.</summary>
    private void RestartDiscord(bool skipConfirm = false)
    {
        var running = DiscordLocator.GetRunningDiscordProcesses().ToList();
        if (running.Count == 0)
            return;

        if (!skipConfirm)
        {
            var confirm = MessageBox.Show(
                "Discord будет закрыт и перезапущен, чтобы применить новый прокси. Продолжить?",
                "Drover Switch",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes)
                return;
        }

        string? exePath;
        try { exePath = running[0].MainModule?.FileName; }
        catch { exePath = null; }

        // kill + relaunch in the background: waiting for Discord to die must not freeze the window
        Task.Run(async () =>
        {
            DiscordLocator.KillAll();
            await Task.Delay(1000);
            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                try { DiscordLocator.Launch(exePath, rightAfterKill: true); }
                catch { /* user can relaunch Discord themselves if this fails */ }
            }
            Application.Current?.Dispatcher.BeginInvoke(() =>
                IsDiscordRunning = DiscordLocator.IsAnyDiscordRunning());
        });
    }

    /// <summary>Discord minimizes to the tray on a close request, so it is killed outright - all of its
    /// processes, until none is left (a half-dead old copy next to a new one hangs the updater).</summary>
    private static void KillDiscordProcesses(IEnumerable<Process> processes) => DiscordLocator.KillAll();

    private bool TryStartDiscord()
    {
        var exePath = DiscordLocator.FindDiscordDirs()
            .Select(DiscordLocator.GetExecutableIn)
            .FirstOrDefault(p => p is not null);

        if (exePath is null)
        {
            MessageBox.Show("Не найден Discord.exe.", "Drover Switch", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        try
        {
            DiscordLocator.Launch(exePath);
            return true;
        }
        catch
        {
            MessageBox.Show("Не удалось запустить Discord.", "Drover Switch", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    /// <summary><paramref name="isStartupCheck"/> is the one run from Start() - nothing is "in
    /// progress" yet right after launch, so an update found there installs itself immediately, no
    /// banner or click needed. Every later check (the 30-second timer) found the app already in active
    /// use, so it only shows the banner and waits for a click instead of yanking the app out from
    /// under the user.</summary>
    private async Task CheckForUpdatesAsync(bool isStartupCheck)
    {
        var result = await UpdateChecker.CheckAsync();
        if (!result.HasUpdate)
            return;

        // Already announced this version - the 30-second timer must not repeat the toast every time.
        if (!isStartupCheck && UpdateAvailable && string.Equals(_pendingSetupTag, result.Tag, StringComparison.OrdinalIgnoreCase))
            return;

        LatestVersionTag = result.Tag;

        if (isStartupCheck)
        {
            NotificationRequested?.Invoke($"Найдено обновление DroverSwitch {result.Tag} - устанавливается...");
            var path = await EnsureSetupDownloadedAsync(result.SetupDownloadUrl, result.Tag);
            if (path is not null)
                LaunchSetupAndShutdown(path);
            return;
        }

        _pendingSetupUrl = result.SetupDownloadUrl;
        _pendingSetupTag = result.Tag;
        UpdateAvailable = true;

        NotificationRequested?.Invoke(
            $"Доступна новая версия DroverSwitch: {result.Tag}. Нажмите на баннер в приложении, чтобы установить.");

        // Fetch it ahead of time so clicking the banner is a near-instant restart-and-update
        // instead of making the user wait through a download first.
        _ = EnsureSetupDownloadedAsync(result.SetupDownloadUrl, result.Tag);
    }

    private bool _manualUpdateCheckRunning;

    /// <summary>"Проверить обновления" from the tray menu: the user asked for it explicitly, so a
    /// found update installs right away (same as the startup check); otherwise a toast says the
    /// installed version is the latest.</summary>
    private async Task CheckUpdatesNowAsync()
    {
        if (_manualUpdateCheckRunning) return;
        _manualUpdateCheckRunning = true;
        try
        {
            NotificationRequested?.Invoke("Проверяю обновления...");
            var result = await UpdateChecker.CheckAsync();
            if (!result.HasUpdate)
            {
                var v = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
                NotificationRequested?.Invoke(
                    $"Обновлений нет: установлена последняя версия{(v is null ? "" : $" {v.Major}.{v.Minor}.{v.Build}")}.");
                return;
            }

            LatestVersionTag = result.Tag;
            _pendingSetupUrl = result.SetupDownloadUrl;
            _pendingSetupTag = result.Tag;
            NotificationRequested?.Invoke($"Найдено обновление DroverSwitch {result.Tag} - устанавливается...");
            var path = await EnsureSetupDownloadedAsync(result.SetupDownloadUrl, result.Tag);
            if (path is not null)
                LaunchSetupAndShutdown(path);
            else
            {
                UpdateAvailable = true;
                NotificationRequested?.Invoke("Не удалось скачать обновление. Попробуйте ещё раз чуть позже.");
            }
        }
        finally
        {
            _manualUpdateCheckRunning = false;
        }
    }

    /// <summary>Click on the "Доступна новая версия" banner: installs at once if the setup is already here,
    /// otherwise shows the download progress on the banner and installs as soon as it finishes.</summary>
    private async void ApplyUpdate()
    {
        _installAfterDownload = true;
        if (UpdateProgress == -1)
            UpdateProgress = null;
        OnPropertyChanged(nameof(UpdateBannerText));
        var path = await EnsureSetupDownloadedAsync(_pendingSetupUrl, _pendingSetupTag);
        if (path is not null)
            LaunchSetupAndShutdown(path);
        else
        {
            _installAfterDownload = false;
            UpdateProgress = -1;
        }
    }

    private string? _downloadedSetupTag;
    private string? _downloadTaskTag;

    /// <summary>Downloads DroverSwitchSetup.exe for the given release, or returns the one already
    /// downloaded for that same release. Concurrent callers (the background prefetch and a banner click)
    /// share one in-flight download.</summary>
    private Task<string?> EnsureSetupDownloadedAsync(string? setupUrl, string? tag)
    {
        if (_downloadedSetupPath is not null && _downloadedSetupTag == tag && File.Exists(_downloadedSetupPath))
            return Task.FromResult<string?>(_downloadedSetupPath);
        if (_downloadTask is not null && _downloadTaskTag == tag)
            return _downloadTask;
        _downloadTaskTag = tag;
        return _downloadTask = DownloadSetupCoreAsync(setupUrl, tag);
    }

    /// <summary>Direct first; GitHub's download servers are often slow or cut off, so on a failure or a
    /// stall (no data for 20 s) it tries again through the active proxy (the local bridge).</summary>
    private async Task<string?> DownloadSetupCoreAsync(string? setupUrl, string? tag)
    {
        if (setupUrl is null || tag is null)
            return null;
        try
        {
            var path = Path.Combine(Path.GetTempPath(), $"DroverSwitchSetup-{tag}.exe");
            var routes = new List<string?> { null };
            if (_bridge is not null && _settings.Profiles.Any(p => p.Name.Equals(_settings.ActiveProfileName, StringComparison.OrdinalIgnoreCase) &&
                                                                     ParsedProxy.Parse(p.ProxyUrl).IsSpecified))
                routes.Add(_bridge.Url);
            foreach (var proxy in routes)
            {
                if (await TryDownloadAsync(setupUrl, path, proxy))
                {
                    _downloadedSetupPath = path;
                    _downloadedSetupTag = tag;
                    UpdateProgress = null;
                    return path;
                }
            }
            return null;
        }
        finally
        {
            if (_downloadTaskTag == tag)
                _downloadTask = null;
        }
    }

    private async Task<bool> TryDownloadAsync(string url, string path, string? proxy)
    {
        var tmp = path + ".part";
        try
        {
            var handler = new HttpClientHandler();
            if (proxy is not null)
            {
                handler.Proxy = new System.Net.WebProxy(proxy);
                handler.UseProxy = true;
            }
            using var http = new HttpClient(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("DroverSwitch-UpdateChecker");
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? 0;
            await using (var src = await resp.Content.ReadAsStreamAsync())
            await using (var dst = File.Create(tmp))
            {
                var buf = new byte[81920];
                long done = 0;
                while (true)
                {
                    using var stall = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(20));
                    var n = await src.ReadAsync(buf, stall.Token);
                    if (n == 0)
                        break;
                    await dst.WriteAsync(buf.AsMemory(0, n));
                    done += n;
                    if (total > 0)
                        UpdateProgress = (int)(done * 100 / total);
                }
                if (total > 0 && done != total)
                    return false;
            }
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            return false;
        }
    }

    private static void LaunchSetupAndShutdown(string path)
    {
        try
        {
            // --auto-update tells Setup this launch already knows DroverSwitch is running and
            // intends to close it - either because this IS the startup check installing itself
            // before anyone could interact with it, or because the user already clicked the banner
            // right here; either way nobody would be around to answer a second confirmation prompt
            // inside Setup itself.
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
            {
                Arguments = "--auto-update",
                UseShellExecute = true,
            });
            Application.Current.Shutdown();
        }
        catch
        {
            MessageBox.Show("Не удалось запустить установщик обновления.", "Drover Switch",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>Full uninstall: removes drover (version.dll, drover-packet.bin, drover.ini) and
    /// DroverSwitch's own companion file from every discovered Discord folder, plus this app's own
    /// saved settings. version.dll is locked while Discord runs, same as during a switch, so a
    /// running Discord is offered to be closed right here instead of just refusing.</summary>
    private void UninstallEverything()
    {
        var running = DiscordLocator.GetRunningDiscordProcesses().ToList();
        if (running.Count > 0)
        {
            var closeConfirm = MessageBox.Show(
                "Discord сейчас запущен — version.dll нельзя удалить, пока он работает. Закрыть Discord и продолжить удаление?",
                "Удалить Drover Switch",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (closeConfirm != MessageBoxResult.Yes)
                return;

            KillDiscordProcesses(running);
            IsDiscordRunning = DiscordLocator.IsAnyDiscordRunning();

            if (DiscordLocator.IsAnyDiscordRunning())
            {
                MessageBox.Show(
                    "Не удалось закрыть Discord. Закройте его вручную и повторите удаление.",
                    "Drover Switch",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }
        }

        var confirm = MessageBox.Show(
            "Будут удалены drover.ini, version.dll, drover-packet.bin и drover-switch.ini из всех " +
            "найденных папок Discord, а также настройки самого DroverSwitch. Discord вернётся к " +
            "прямому соединению без прокси. Это необратимо. Продолжить?",
            "Удалить Drover Switch",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
            return;

        var lockedFiles = new List<string>();
        foreach (var dir in DiscordLocator.FindDiscordDirs())
        {
            TryDelete(Path.Combine(dir, DiscordLocator.DllFileName), lockedFiles);
            TryDelete(Path.Combine(dir, DiscordLocator.OptionsFileName), lockedFiles);
            TryDelete(Path.Combine(dir, DiscordLocator.PacketFileName), lockedFiles);
            // Older versions mirrored a drover-switch.ini companion file here - no longer written,
            // but still cleaned up on uninstall in case a leftover one is still sitting around.
            TryDelete(Path.Combine(dir, "drover-switch.ini"), lockedFiles);
        }

        AutostartService.SetEnabled(false);
        SettingsStore.Delete();
        ShellIntegration.RemoveAll();

        if (lockedFiles.Count > 0)
        {
            MessageBox.Show(
                "Drover Switch удалён, но не удалось удалить файлы (возможно, заняты другим процессом):\n\n" +
                string.Join("\n", lockedFiles),
                "Drover Switch",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        else
        {
            MessageBox.Show("Drover Switch удалён.", "Drover Switch", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        Application.Current.Shutdown();
    }

    private static void TryDelete(string path, List<string> lockedFiles)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Most likely still locked by a lingering process holding version.dll open - surface
            // this to the caller instead of swallowing it, so the user knows uninstall was partial.
            lockedFiles.Add(path);
        }
    }

    /// <param name="autoRestartDiscord">Automatic failover while Discord is running: drover only reads
    /// drover.ini when Discord starts, so without a restart the switch would do nothing until the user
    /// restarts Discord by hand - meanwhile Discord stays unreachable. Restart it right away instead.</param>
    private void ActivateInternal(ProfileItemViewModel item, bool notifyAuto, bool autoRestartDiscord = false)
    {
        var allDirs = DiscordLocator.FindDiscordDirs();
        if (allDirs.Count == 0)
        {
            MessageBox.Show(
                "Discord не найден на этом компьютере.",
                "Drover Switch",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        // version.dll is locked by Discord for as long as it's running (Windows won't let it be
        // deleted or overwritten), and swapping it out from under a live process is exactly what
        // was hanging the client/voice before - only reinstall it when Discord is confirmed
        // closed. drover.ini itself is a plain file drover only reads once at its own startup, so
        // rewriting it is always safe and is what makes the switch "ready for next launch" even
        // while Discord is still open right now.
        var discordClosed = !DiscordLocator.IsAnyDiscordRunning();

        foreach (var dir in allDirs)
            DroverInstaller.EnsureInstalled(dir);

        if (discordClosed)
        {
            foreach (var dir in allDirs)
                DroverInstaller.Uninstall(dir);
        }

        DroverIniService.WriteProxyToAllDirs(allDirs, IniProxyFor(item.Model));

        if (discordClosed)
        {
            foreach (var dir in allDirs)
                DroverInstaller.Reinstall(dir);
        }

        SetActiveProfileName(item.Name);
        Save();

        foreach (var p in Profiles)
            p.IsActive = p.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase);

        if (notifyAuto && autoRestartDiscord && !discordClosed &&
            TakeAutoRestart($"Переключено на «{item.Name}», но Discord недавно уже перезапускался автоматически."))
        {
            RestartDiscord(skipConfirm: true);
            NotificationRequested?.Invoke($"Discord был недоступен — автоматически переключено на «{item.Name}», Discord перезапущен.");
        }
        else if (notifyAuto)
        {
            // A background action popping up a blocking dialog would be jarring - the toast is
            // enough, and the Discord status card's own Restart button is still right there.
            NotificationRequested?.Invoke($"Автоматически переключено на «{item.Name}».");
        }
        else if (!discordClosed)
        {
            // Wpf.Ui.Controls.MessageBox (tried first, for custom "ОК"/"Закрыть" button text)
            // rendered as an empty box in practice - route through TrayPopup instead, same as
            // every other dialog in this app, with a small hand-built FluentWindow that's already
            // proven to actually show its content.
            RestartPromptRequested?.Invoke();
        }
    }

    /// <summary>Called back by TrayPopup after the user clicks "ОК" on the restart prompt.</summary>
    public void ConfirmRestartAfterSwitch() => RestartDiscord(skipConfirm: true);

    /// <summary>Installs version.dll into every discovered Discord folder that doesn't have it yet -
    /// called once at startup so the user never has to run drover.exe's own installer by hand.
    /// Only ever creates missing files, so it's safe even while Discord is running. Runs from the
    /// constructor (before anyone could've subscribed to NotificationRequested yet), so it just
    /// records whether anything was installed and Start() raises the toast once a subscriber exists.</summary>
    private void EnsureDroverInstalledEverywhere()
    {
        foreach (var dir in DiscordLocator.FindDiscordDirs())
        {
            var alreadyHadIt = File.Exists(Path.Combine(dir, DiscordLocator.DllFileName));
            if (DroverInstaller.UpgradeIfOutdated(dir))
                _droverJustUpgraded = true;
            if (DroverInstaller.EnsureInstalled(dir) && !alreadyHadIt)
                _droverJustAutoInstalled = true;
        }
        if (SyncDroverToNewDirs())
            _droverJustUpgraded = true;
    }

    /// <summary>Discord updates itself into a new app-* folder (Discord 2.x's phoenix launcher, which drover can't
    /// load into, starts it directly) - that folder has neither version.dll nor drover.ini, so Discord would run
    /// there without the proxy. Every check cycle: install the DLL, write the active profile's drover.ini and
    /// replace an outdated DLL. Returns true if a folder Discord may already be running from was changed.</summary>
    private bool SyncDroverToNewDirs()
    {
        var active = _settings.Profiles.ToArray().FirstOrDefault(p =>
            p.Name.Equals(_settings.ActiveProfileName, StringComparison.OrdinalIgnoreCase));
        var expected = active is null ? null : IniProxyFor(active);
        var changedDirs = new List<string>();
        foreach (var dir in DiscordLocator.FindDiscordDirs())
        {
            try
            {
                var changed = DroverInstaller.UpgradeIfOutdated(dir);
                if (!File.Exists(Path.Combine(dir, DiscordLocator.DllFileName)) && DroverInstaller.EnsureInstalled(dir))
                    changed = true;
                // missing drover.ini (new Discord folder) or the old login URL that has to go through the bridge now
                if (expected is not null && (DroverIniService.ReadProxy(dir) ?? "").Trim() != expected)
                {
                    DroverIniService.WriteProxyToAllDirs(new[] { dir }, expected);
                    changed = true;
                }
                if (changed)
                    changedDirs.Add(dir);
            }
            catch { /* folder being written by Discord's updater - next cycle */ }
        }
        // restart only when Discord is running from a changed folder: a fresh app-* that Discord's own updater
        // is still filling must not be interrupted
        return changedDirs.Count > 0 && DiscordLocator.GetRunningDiscordProcesses().Any(p =>
        {
            try { return changedDirs.Any(d => p.MainModule?.FileName?.StartsWith(d, StringComparison.OrdinalIgnoreCase) == true); }
            catch { return false; }
        });
    }

    /// <summary>Drover DLL or drover.ini changed under a running Discord: restart it right away (it may be stuck
    /// in "Update failed" with the old core - asking first would just leave it there).</summary>
    private DateTime _lastAutoRestart = DateTime.MinValue;

    /// <summary>Automatic restarts (after a Drover update, on failover) at most once per 3 minutes, so whatever
    /// goes wrong can't turn into Discord restarting over and over; a manual restart is never limited.</summary>
    private bool TakeAutoRestart(string reasonIfSkipped)
    {
        if (DateTime.UtcNow - _lastAutoRestart < TimeSpan.FromMinutes(3))
        {
            NotificationRequested?.Invoke(reasonIfSkipped + " Перезапустите Discord, когда будет удобно.");
            return false;
        }
        _lastAutoRestart = DateTime.UtcNow;
        return true;
    }

    private void NotifyDroverUpdated()
    {
        if (!DiscordLocator.IsAnyDiscordRunning())
            return;
        if (!TakeAutoRestart("Drover обновлён, но Discord недавно уже перезапускался автоматически."))
            return;
        RestartDiscord(skipConfirm: true);
        NotificationRequested?.Invoke("Drover обновлён — Discord перезапущен.");
    }

    private async Task RunCheckCycleAsync()
    {
        if (IsChecking)
            return;
        IsChecking = true;

        try
        {
            if (await Task.Run(SyncDroverToNewDirs))
                NotifyDroverUpdated();
            IsDiscordRunning = DiscordLocator.IsAnyDiscordRunning();

            // Rows keep showing their last known ping while a new cycle runs instead of flashing
            // to "checking" - the header spinner (bound to IsChecking) is the one "refreshing" cue.
            var snapshot = Profiles.ToList();

            var tgOn = _settings.TgWsEnabled;
            var tgTask = Task.WhenAll(snapshot.Select(p => tgOn ? ProxyHealthChecker.CheckTelegramAsync(p.ProxyUrl) : Task.FromResult(false)));
            var checks = await Task.WhenAll(
                snapshot.Select(p => ProxyHealthChecker.CheckAsync(p.ProxyUrl)));
            var results = checks.Select(c => c.Reachable).ToArray();
            var tg = await tgTask;

            for (var i = 0; i < snapshot.Count; i++)
            {
                snapshot[i].LatencyMs = checks[i].LatencyMs;
                snapshot[i].Status = results[i] ? ProfileStatus.Online : ProfileStatus.Offline;
                snapshot[i].TgReachable = tg[i];
            }

            var active = snapshot.FirstOrDefault(p =>
                p.Name.Equals(_settings.ActiveProfileName, StringComparison.OrdinalIgnoreCase));
            StatusChanged?.Invoke(active?.Status ?? ProfileStatus.Unknown);

            if (!AutoModeEnabled || active is null)
            {
                _consecutiveActiveFailures = 0;
                return;
            }

            var activeIndex = snapshot.IndexOf(active);
            if (results[activeIndex])
            {
                _consecutiveActiveFailures = 0;
                return;
            }

            // Require two consecutive failed checks before failing over, so one flaky probe doesn't flap it.
            _consecutiveActiveFailures++;
            if (_consecutiveActiveFailures < 2)
                return;

            // Fastest reachable profile wins (lowest measured latency), not just the next in the list.
            var candidate = Enumerable.Range(0, snapshot.Count)
                .Where(i => !snapshot[i].Name.Equals(active.Name, StringComparison.OrdinalIgnoreCase) && results[i])
                .OrderBy(i => checks[i].LatencyMs ?? int.MaxValue)
                .Select(i => snapshot[i])
                .FirstOrDefault();

            if (candidate is not null)
            {
                _consecutiveActiveFailures = 0;
                var discordWasRunning = DiscordLocator.IsAnyDiscordRunning();
                ActivateInternal(candidate, notifyAuto: true, autoRestartDiscord: discordWasRunning);
            }
            else if (DateTime.UtcNow - _lastAllOfflineNotification > TimeSpan.FromMinutes(5))
            {
                _lastAllOfflineNotification = DateTime.UtcNow;
                NotificationRequested?.Invoke("Все прокси недоступны.");
            }
        }
        finally
        {
            IsChecking = false;
        }
    }

    /// <summary>First-run only (gated by the caller): if drover.ini already has a proxy configured -
    /// set up by hand before the switcher existed - import it as the active profile instead of
    /// silently hiding what's actually in effect behind the default "Прямое соединение" seed.</summary>
    private void ImportExistingDroverIniProxyIfAny()
    {
        foreach (var dir in DiscordLocator.FindDroverInstalledDirs(DiscordLocator.FindDiscordDirs()))
        {
            var existingProxy = DroverIniService.ReadProxy(dir);
            if (string.IsNullOrWhiteSpace(existingProxy) || existingProxy.StartsWith("http://127.0.0.1:"))
                continue;

            var imported = new ProxyProfile { Name = "Текущий", ProxyUrl = existingProxy };
            _settings.Profiles = new List<ProxyProfile> { imported };
            SetActiveProfileName(imported.Name);
            return;
        }
    }

    private void RebuildProfilesCollection()
    {
        Profiles.Clear();
        foreach (var profile in _settings.Profiles)
        {
            Profiles.Add(new ProfileItemViewModel(
                profile,
                item => EditProfileRequested?.Invoke(item.Model),
                item => RemoveProfile(item))
            {
                IsActive = profile.Name.Equals(_settings.ActiveProfileName, StringComparison.OrdinalIgnoreCase),
            });
        }
    }

    /// <summary>The only persistence DroverSwitch's own state has - %AppData%\DroverSwitch\
    /// settings.json. No longer mirrored into Discord's own (version-numbered, auto-update-churned)
    /// install folder; that mirroring was fragile by construction and this app already installs
    /// itself under %AppData% now too, so keeping all of its own state there is simpler and more
    /// robust than spreading it across two places.</summary>
    private void Save()
    {
        SettingsStore.Save(_settings);
        _xswiftLink?.Poke(); // профили могли измениться — X Swift с автосинхронизацией заберёт их сразу
    }

    /// <summary>Подпись блока X Swift: подключён ли он сейчас и когда последний раз принял прокси.</summary>
    public string XSwiftSubtitle =>
        _xswiftLink is { NmActive: true } l
            ? "  подключён" + (l.LastSync is { } t ? $" · синхр. {t:HH:mm}" : "")
            : "  прокси в браузере";

    public void Dispose()
    {
        NativeMessaging.DeleteIpc();
        TgWsService.Stop();
        _timer.Stop();
        _updateCheckTimer.Stop();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
