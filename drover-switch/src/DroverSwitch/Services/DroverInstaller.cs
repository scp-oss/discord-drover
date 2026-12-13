using System;
using System.IO;
using System.Security.Cryptography;

namespace DroverSwitch.Services;

/// <summary>
/// Auto-installs drover's version.dll (and a default drover-packet.bin) into a Discord folder the
/// first time DroverSwitch runs there, the same way drover.exe's own installer does
/// (installer/Main.pas: btnInstallClick copies DLL_FILENAME plus GetExtraFilenames into every
/// discovered app-* dir) - so the user never has to run that installer by hand first. Both files
/// are bundled as embedded resources at build time, fetched straight from the upstream
/// hdrover/discord-drover release (see the GitHub Actions workflow); DroverSwitch never modifies
/// drover's own source, it just ships the same binaries drover.exe would have installed.
/// </summary>
public static class DroverInstaller
{
    private const string DllResourceName = "DroverSwitch.Resources.version.dll";
    private const string PacketResourceName = "DroverSwitch.Resources.drover-packet.bin";

    /// <summary>True if version.dll ends up present in discordDir - already there, or just installed.
    /// Only ever creates files that are missing, never touches an existing one, so it's safe to call
    /// regardless of whether Discord is currently running.
    ///
    /// drover-packet.bin is seeded here too, but only when entirely absent: per drover's own README
    /// it's meant to be hand-edited/replaced by the user to work around voice blocking on their
    /// network ("re-read before every connection, no restart needed") - unlike version.dll, a
    /// switch must never overwrite it, or it would silently discard that customization.</summary>
    public static bool EnsureInstalled(string discordDir)
    {
        var dllPath = Path.Combine(discordDir, DiscordLocator.DllFileName);
        if (!File.Exists(dllPath))
            WriteFromResource(DllResourceName, dllPath);

        var packetPath = Path.Combine(discordDir, DiscordLocator.PacketFileName);
        if (!File.Exists(packetPath))
            WriteFromResource(PacketResourceName, packetPath);

        return File.Exists(dllPath);
    }

    /// <summary>Deletes version.dll if present. Discord locks the DLL for as long as it's running,
    /// so this (and <see cref="Reinstall"/>) must only be called while Discord is confirmed closed -
    /// callers check DiscordLocator.IsAnyDiscordRunning() first. Never touches drover-packet.bin.</summary>
    public static bool Uninstall(string discordDir)
    {
        var dllPath = Path.Combine(discordDir, DiscordLocator.DllFileName);
        try
        {
            if (File.Exists(dllPath))
                File.Delete(dllPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Delete-then-recreate, so a switch always leaves behind a known-fresh copy of the DLL
    /// rather than assuming whatever was already there was still intact. Discord-closed only, same
    /// reason as <see cref="Uninstall"/>. Never touches drover-packet.bin.</summary>
    public static bool Reinstall(string discordDir)
    {
        Uninstall(discordDir);
        return WriteFromResource(DllResourceName, Path.Combine(discordDir, DiscordLocator.DllFileName));
    }

    /// <summary>Replaces a version.dll that differs from the bundled one (an older drover left by an earlier
    /// DroverSwitch - e.g. the pre-PR #84 core that lets Discord 1.0.9273+'s updater bypass the proxy and
    /// hang on "updating"). A DLL loaded by a running Discord can't be overwritten but can be renamed, so the
    /// old file is moved aside and the new one written: the running Discord keeps the old copy until it
    /// restarts, the next start gets the new one. Returns true if the DLL was replaced.</summary>
    public static bool UpgradeIfOutdated(string discordDir)
    {
        var dllPath = Path.Combine(discordDir, DiscordLocator.DllFileName);
        RemoveAsideCopies(discordDir);
        if (!File.Exists(dllPath))
            return false;

        byte[] bundledHash;
        using (var res = typeof(DroverInstaller).Assembly.GetManifestResourceStream(DllResourceName))
        {
            if (res is null)
                return false;
            bundledHash = SHA256.HashData(res);
        }
        try
        {
            using var current = new FileStream(dllPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (SHA256.HashData(current).AsSpan().SequenceEqual(bundledHash))
                return false;
        }
        catch
        {
            return false;
        }

        var aside = dllPath + ".old-" + DateTime.Now.Ticks;
        try
        {
            File.Move(dllPath, aside);
        }
        catch
        {
            return false;
        }
        if (!WriteFromResource(DllResourceName, dllPath))
        {
            try { File.Move(aside, dllPath); } catch { /* leave the aside copy, next run retries */ }
            return false;
        }
        try { File.Delete(aside); } catch { /* still loaded by a running Discord - removed on a later run */ }
        return true;
    }

    /// <summary>Deletes version.dll.old-* copies left by <see cref="UpgradeIfOutdated"/> once nothing holds them.</summary>
    private static void RemoveAsideCopies(string discordDir)
    {
        try
        {
            foreach (var f in Directory.GetFiles(discordDir, DiscordLocator.DllFileName + ".old-*"))
            {
                try { File.Delete(f); } catch { /* still in use */ }
            }
        }
        catch { /* folder gone */ }
    }

    private static bool WriteFromResource(string resourceName, string destPath)
    {
        using var resourceStream = typeof(DroverInstaller).Assembly.GetManifestResourceStream(resourceName);
        if (resourceStream is null)
            return false; // local/dev build without the fetched files - nothing to install from.

        try
        {
            using var file = File.Create(destPath);
            resourceStream.CopyTo(file);
            return true;
        }
        catch
        {
            return false; // e.g. permissions - caller just treats this dir as not installed.
        }
    }
}
