using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using NullZip.App.Views;
using NullZip.Core.Cli;
using NullZip.Core.Integration;

namespace NullZip.App.Services;

/// <summary>
/// Removes a per-user NullZip installation: Explorer integration, shortcuts, the Apps &amp; features
/// entry, and finally the installation folder itself. User settings and archives are kept.
/// </summary>
public static class Uninstaller
{
    private const uint MoveFileDelayUntilReboot = 0x00000004;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string existingFileName, string? newFileName, uint flags);

    public static int Run(IReadOnlyList<string> args)
    {
        var silent = LaunchArguments.HasFlag(args, LaunchArguments.SilentFlag);
        if (!silent)
        {
            var confirmed = ConfirmDialog.Ask(
                null,
                "Uninstall NullZip?",
                "NullZip will be removed for this Windows account, along with its Explorer context menus, archive associations, shortcuts, and Apps & features entry. Your settings and archives are kept.",
                "Uninstall",
                "Keep NullZip");
            if (!confirmed)
            {
                return 0;
            }
        }

        var installLocation = ReadInstallLocation();
        try
        {
            CloseRunningInstances();
            ShellIntegration.UninstallAssociations();
            ShellIntegration.UninstallContextMenus();
            RemoveShortcuts();
            RemoveUpdateCache();
            Registry.CurrentUser.DeleteSubKeyTree(ShellDefinitions.UninstallKey, throwOnMissingSubKey: false);
            ScheduleInstallFolderRemoval(installLocation);
            return 0;
        }
        catch
        {
            return 1;
        }
    }

    /// <summary>Closes any visible or tray-resident NullZip window so its files can be removed.</summary>
    private static void CloseRunningInstances()
    {
        foreach (var process in Process.GetProcessesByName(InstallLayout.AppName))
        {
            using (process)
            {
                if (process.Id == Environment.ProcessId)
                {
                    continue;
                }

                try
                {
                    if (process.CloseMainWindow() && process.WaitForExit(4000))
                    {
                        continue;
                    }

                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // The process may have exited while we were waiting.
                }
            }
        }
    }

    private static string? ReadInstallLocation()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ShellDefinitions.UninstallKey);
            return key?.GetValue("InstallLocation") as string;
        }
        catch
        {
            return null;
        }
    }

    private static void RemoveShortcuts()
    {
        try
        {
            var startMenu = InstallLayout.StartMenuShortcutPath(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
            DeleteFileIfExists(startMenu);

            var desktop = InstallLayout.DesktopShortcutPath(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            DeleteFileIfExists(desktop);
        }
        catch
        {
            // Shortcut cleanup is best-effort.
        }
    }

    private static void DeleteFileIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static void RemoveUpdateCache()
    {
        try
        {
            var updates = InstallLayout.UpdatesDirectory(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            if (Directory.Exists(updates))
            {
                Directory.Delete(updates, recursive: true);
            }
        }
        catch
        {
            // Cached installers are harmless if a file is still in use.
        }
    }

    private static void ScheduleInstallFolderRemoval(string? installLocation)
    {
        if (string.IsNullOrWhiteSpace(installLocation))
        {
            return;
        }

        string installDir;
        string processPath;
        try
        {
            installDir = Path.GetFullPath(installLocation).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            processPath = Path.GetFullPath(Environment.ProcessPath ?? string.Empty);
        }
        catch
        {
            return;
        }

        // Only remove the folder when the running executable lives inside the recorded install
        // location. This keeps running --uninstall from a development build from deleting source output.
        var installedExe = InstallLayout.InstalledExePath(installDir);
        if (!string.Equals(processPath, installedExe, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (installDir.Length <= 3 || !Directory.Exists(installDir))
        {
            return;
        }

        try
        {
            // Explorer usually keeps NullZip.Shell.dll mapped after its registry registration is
            // removed. Move it out of the install folder so rmdir can remove the rest.
            ParkLockedShellExtension(installDir);

            var shell = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            var command = $"/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"{installDir}\"";
            Process.Start(new ProcessStartInfo(shell, command)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetTempPath()
            });
        }
        catch
        {
            // The app is still removed from Apps & features and Explorer even if folder cleanup fails.
        }
    }

    private static void ParkLockedShellExtension(string installDir)
    {
        var shellDll = ShellDefinitions.ShellExtensionPath(InstallLayout.InstalledExePath(installDir));
        try
        {
            if (!File.Exists(shellDll))
            {
                return;
            }

            try
            {
                File.Delete(shellDll);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still loaded by Explorer; a mapped DLL can be renamed or moved away.
            }

            var parked = Path.Combine(Path.GetTempPath(), $"NullZip.Shell.{Guid.NewGuid():N}.old.dll");
            try
            {
                File.Move(shellDll, parked);
            }
            catch
            {
                // Temp may be on another volume. Park beside the install folder instead so the
                // locked DLL can still leave the install folder on the same volume.
                var parent = Path.GetDirectoryName(installDir) ?? Path.GetTempPath();
                parked = Path.Combine(parent, $"NullZip.Shell.{Guid.NewGuid():N}.old.dll");
                File.Move(shellDll, parked);
            }

            try
            {
                File.Delete(parked);
            }
            catch
            {
                MoveFileExW(parked, null, MoveFileDelayUntilReboot);
            }
        }
        catch
        {
            // Folder removal falls back to the delayed rmdir below.
        }
    }
}
