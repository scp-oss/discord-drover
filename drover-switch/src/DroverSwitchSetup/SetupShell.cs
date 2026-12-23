using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DroverSwitchSetup;

/// <summary>Makes DroverSwitch a regular installed program: "Drover Switch" in the Start menu (and on the
/// desktop the first time - a desktop shortcut the user deleted is not brought back by later updates) and an
/// entry in Windows "Installed apps" whose uninstall runs DroverSwitch.exe --uninstall.</summary>
internal static class SetupShell
{
    internal const string DisplayName = "Drover Switch";
    /// <summary>Name up to 0.2.38 - its shortcuts are replaced by the new ones.</summary>
    internal const string OldDisplayName = "Discord Drover";
    internal const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DroverSwitch";

    private static string StartMenuLink => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Programs), DisplayName + ".lnk");
    private static string DesktopLink => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), DisplayName + ".lnk");

    public static void Apply(string exePath, string installDir, Version? version)
    {
        try
        {
            // переименование 0.2.39: ярлыки «Drover Switch» → «Drover Switch» (на рабочем столе — только если был)
            var oldStart = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), OldDisplayName + ".lnk");
            var oldDesk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), OldDisplayName + ".lnk");
            var hadOld = File.Exists(oldStart);
            var hadOldDesk = File.Exists(oldDesk);
            try { File.Delete(oldStart); } catch { /* not there */ }
            try { File.Delete(oldDesk); } catch { /* not there */ }
            var firstTime = !File.Exists(StartMenuLink) && !hadOld;
            CreateShortcut(StartMenuLink, exePath, installDir);
            if (firstTime || hadOldDesk)
                CreateShortcut(DesktopLink, exePath, installDir);
        }
        catch { /* shortcuts are a convenience - never fail the install over them */ }

        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(UninstallKey);
            k.SetValue("DisplayName", DisplayName);
            k.SetValue("DisplayVersion", version is null ? "" : $"{version.Major}.{version.Minor}.{version.Build}");
            k.SetValue("Publisher", "scp-oss");
            k.SetValue("DisplayIcon", exePath);
            k.SetValue("InstallLocation", installDir);
            k.SetValue("UninstallString", $"\"{exePath}\" --uninstall");
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            k.SetValue("EstimatedSize", (int)(new FileInfo(exePath).Length / 1024), RegistryValueKind.DWord);
        }
        catch { /* same */ }
    }

    private static void CreateShortcut(string linkPath, string target, string workDir)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("WScript.Shell");
        var shell = Activator.CreateInstance(shellType)!;
        try
        {
            var link = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { linkPath })!;
            try
            {
                var t = link.GetType();
                t.InvokeMember("TargetPath", BindingFlags.SetProperty, null, link, new object[] { target });
                t.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, link, new object[] { workDir });
                t.InvokeMember("IconLocation", BindingFlags.SetProperty, null, link, new object[] { target + ",0" });
                t.InvokeMember("Description", BindingFlags.SetProperty, null, link, new object[] { "Переключатель прокси для Discord" });
                t.InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
            }
            finally { Marshal.FinalReleaseComObject(link); }
        }
        finally { Marshal.FinalReleaseComObject(shell); }
    }
}
