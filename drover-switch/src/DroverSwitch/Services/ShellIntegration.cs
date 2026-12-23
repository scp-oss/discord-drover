using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace DroverSwitch.Services;

/// <summary>Counterpart of DroverSwitchSetup's SetupShell: on a full uninstall removes the Start menu and desktop
/// shortcuts, the "Installed apps" entry and, once this process has exited, the install folder itself.</summary>
public static class ShellIntegration
{
    private const string DisplayName = "Drover Switch";
    private const string OldDisplayName = "Discord Drover"; // up to 0.2.38
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DroverSwitch";

    public const string UninstallArg = "--uninstall";

    public static void RemoveAll()
    {
        foreach (var folder in new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.DesktopDirectory })
        {
            foreach (var name in new[] { DisplayName, OldDisplayName })
            {
                try { File.Delete(Path.Combine(Environment.GetFolderPath(folder), name + ".lnk")); }
                catch { /* not there */ }
            }
        }
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false); }
        catch { /* not there */ }
        NativeMessaging.Unregister();

        // Installed copy lives in %AppData%\DroverSwitch (see DroverSwitchSetup). A running exe can't delete
        // itself: a hidden cmd waits a few seconds for this process to exit, then removes the folder.
        var installDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DroverSwitch");
        var self = Environment.ProcessPath;
        if (self is null || !self.StartsWith(installDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return;
        try
        {
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c timeout /t 4 /nobreak >nul & rmdir /s /q \"{installDir}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
        }
        catch { /* folder stays - harmless */ }
    }
}
