using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DroverSwitch.Models;
using DroverSwitch.Services;
using DroverSwitch.ViewModels;
using DroverSwitch.Views;
using H.NotifyIcon;
using Wpf.Ui.Appearance;

namespace DroverSwitch;

public partial class App : Application
{
    private TaskbarIcon? _trayIcon;
    private TrayViewModel? _viewModel;
    private TrayPopup? _popup;
    private Mutex? _singleInstanceMutex;

    private static readonly string CrashLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DroverSwitch", "crash.log");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Elevated helper run (UAC prompt shows "DroverSwitch"): only write the firewall rule and exit -
        // no single-instance check, no tray.
        if (e.Args.Length > 1 && e.Args[0] == TgWsService.FirewallArg)
        {
            Shutdown(TgWsService.ApplyFirewallRule(e.Args[1]) ? 0 : 1);
            return;
        }

        // No "Global\" prefix on purpose: this should block a second copy for the same Windows
        // user session (double-click the exe again, or autostart + a manual launch), not stop a
        // different user on a shared machine from running their own.
        var uninstall = Array.IndexOf(e.Args, ShellIntegration.UninstallArg) >= 0;
        _singleInstanceMutex = new Mutex(initiallyOwned: true, "DroverSwitch-SingleInstance", out var createdNew);
        // "Перезапустить" from the tray menu: the old copy is exiting right now - wait for it instead of bowing out.
        if (!createdNew && Array.IndexOf(e.Args, TrayViewModel.RestartArg) >= 0)
        {
            try { createdNew = _singleInstanceMutex.WaitOne(TimeSpan.FromSeconds(20)); }
            catch (AbandonedMutexException) { createdNew = true; }
        }
        if (!createdNew)
        {
            // Start menu / desktop shortcut clicked while already running: open the running copy's window
            // (or start its uninstall, when Windows "Installed apps" ran us with --uninstall).
            if (!SignalRunningInstance(uninstall ? UninstallSignalName : ShowSignalName))
                MessageBox.Show(
                    "Discord Drover уже запущен — ищите значок в системном трее.",
                    "Discord Drover",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            Shutdown();
            return;
        }

        // A tray app has no console, so an unhandled exception otherwise just vanishes the
        // process with no visible sign of what happened - log and show it instead.
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            ReportCrash(args.ExceptionObject as Exception, "AppDomain.UnhandledException");
        DispatcherUnhandledException += (_, args) =>
        {
            ReportCrash(args.Exception, "DispatcherUnhandledException");
            args.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            ReportCrash(args.Exception, "TaskScheduler.UnobservedTaskException");
            args.SetObserved();
        };

        try
        {
            StartTrayApp();
            ListenForSignals();
            if (uninstall)
                _viewModel!.UninstallCommand.Execute(null);
        }
        catch (Exception ex)
        {
            ReportCrash(ex, "OnStartup");
        }
    }

    private const string ShowSignalName = "DroverSwitch-Show";
    private const string UninstallSignalName = "DroverSwitch-Uninstall";

    private static bool SignalRunningInstance(string name)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(name, out var handle))
                return false;
            using (handle)
                handle.Set();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void ListenForSignals()
    {
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName);
        var uninstall = new EventWaitHandle(false, EventResetMode.AutoReset, UninstallSignalName);
        var thread = new Thread(() =>
        {
            while (true)
            {
                var which = WaitHandle.WaitAny(new WaitHandle[] { show, uninstall });
                Dispatcher.BeginInvoke(() =>
                {
                    if (which == 1)
                        _viewModel?.UninstallCommand.Execute(null);
                    else if (_popup is { IsVisible: false })
                        _popup.ToggleNearTray();
                    else
                        _popup?.Activate();
                });
            }
        }) { IsBackground = true, Name = "DroverSwitch signals" };
        thread.Start();
    }

    private void StartTrayApp()
    {
        ApplicationThemeManager.ApplySystemTheme();

        _viewModel = new TrayViewModel();
        _popup = new TrayPopup(_viewModel);

        _trayIcon = new TaskbarIcon
        {
            ToolTipText = "Discord Drover — переключатель прокси",
            IconSource = TrayIconFactory.GetDot(ProfileStatus.Unknown),
        };
        _trayIcon.ForceCreate();
        _trayIcon.TrayLeftMouseUp += (_, _) => _popup?.ToggleNearTray();

        // Clicking the Windows toast itself used to do nothing. If it was the "update available"
        // one, jump straight to installing instead of making the user go find the banner in the
        // popup themselves; for every other toast, just open the popup, same as a left-click.
        _trayIcon.TrayBalloonTipClicked += (_, _) =>
        {
            if (_viewModel!.UpdateAvailable)
                _viewModel.ApplyUpdateCommand.Execute(null);
            else
                _popup?.ToggleNearTray();
        };

        // Right-click gives quick access to Open/Exit and the full uninstall without needing the
        // left-click popup first - the uninstall button used to also live in the popup itself, but
        // a rare destructive action didn't need a permanent spot in the everyday window too.
        var openMenuItem = new MenuItem { Header = "Открыть" };
        openMenuItem.Click += (_, _) => _popup?.ToggleNearTray();

        // The add dialog is owned by the popup (an owner must have been shown), so open the popup first.
        var addMenuItem = new MenuItem { Header = "Добавить прокси..." };
        addMenuItem.Click += (_, _) =>
        {
            if (_popup is { IsVisible: false }) _popup.ToggleNearTray();
            _viewModel!.AddProfileCommand.Execute(null);
        };

        _trayIcon.ContextMenu = new ContextMenu
        {
            Items =
            {
                new MenuItem { Header = $"Версия: {GetVersionText()}", IsEnabled = false },
                new Separator(),
                openMenuItem,
                addMenuItem,
                new MenuItem { Header = "Проверить обновления", Command = _viewModel.CheckUpdatesNowCommand },
                new MenuItem { Header = "Перезапустить Discord Drover", Command = _viewModel.RestartSelfCommand },
                new Separator(),
                new MenuItem { Header = "Удалить Discord Drover", Command = _viewModel.UninstallCommand },
                new Separator(),
                new MenuItem { Header = "Выход", Command = _viewModel.ExitCommand },
            },
        };

        _viewModel.StatusChanged += status =>
            Dispatcher.Invoke(() => _trayIcon!.IconSource = TrayIconFactory.GetDot(status));

        _viewModel.NotificationRequested += message =>
            Dispatcher.Invoke(() => _trayIcon!.ShowNotification("Discord Drover", message));

        _viewModel.Start();
    }

    private static string GetVersionText()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        return version is null ? "неизвестна" : $"{version.Major}.{version.Minor}.{version.Build}";
    }

    /// <summary>WPF's own WindowChrome machinery (used by every FluentWindow for its custom title
    /// bar) calls into DwmExtendFrameIntoClientArea whenever Windows toggles desktop composition -
    /// which happens transiently during an RDP session, a lock/unlock, or a GPU driver reset - and
    /// throws if composition happens to be off at that exact moment. WPF re-applies the frame once
    /// composition comes back on its own; it's not a real crash and not worth alarming the user over.</summary>
    private static bool IsBenignDwmCompositionError(Exception? ex) =>
        ex is System.Runtime.InteropServices.COMException { HResult: unchecked((int)0x80263001) };

    private static void ReportCrash(Exception? ex, string source)
    {
        if (IsBenignDwmCompositionError(ex))
            return;

        var text = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}\n{ex}\n\n";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CrashLogPath)!);
            File.AppendAllText(CrashLogPath, text);
        }
        catch
        {
            // If we can't even write the log, the MessageBox below is the only record left.
        }

        MessageBox.Show(
            $"DroverSwitch столкнулся с ошибкой ({source}):\n\n{ex?.Message}\n\nПодробности записаны в:\n{CrashLogPath}",
            "DroverSwitch - ошибка",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _trayIcon?.Dispose();
        _viewModel?.Dispose();

        if (_singleInstanceMutex is not null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); }
            catch (ApplicationException) { /* never acquired (e.g. the duplicate-instance exit path) */ }
            _singleInstanceMutex.Dispose();
        }

        base.OnExit(e);
    }
}
