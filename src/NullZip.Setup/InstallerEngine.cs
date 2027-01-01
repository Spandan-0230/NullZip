using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using NullZip.Core.Integration;

namespace NullZip.Setup;

public sealed class InstallOptions
{
    public string InstallDirectory { get; set; } = InstallLayout.DefaultInstallDirectory(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    public bool DesktopShortcut { get; set; }
    public bool CreateContextMenus { get; set; } = true;
    public bool AssociateArchives { get; set; } = true;
    public bool LaunchAfterInstall { get; set; } = true;
    public bool Silent { get; set; }
    public int? WaitForProcessId { get; set; }
}

public sealed record ParsedInstallArguments(InstallOptions Options, bool SilentRequested, string? Error);

public sealed record InstallResult(bool Success, string Message, string? InstalledExePath = null);

/// <summary>
/// Per-user installer: unpacks the embedded application payload, writes shortcuts and the
/// Apps &amp; features uninstall entry, and asks the installed app to register Explorer verbs
/// and archive associations through its headless maintenance flags.
/// </summary>
public static class InstallerEngine
{
    private const string PayloadResourceName = "NullZip.Setup.payload.zip";
    private const uint MoveFileDelayUntilReboot = 0x00000004;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string existingFileName, string? newFileName, uint flags);

    public static string Version =>
        typeof(InstallerEngine).Assembly.GetName().Version?.ToString(3) ?? "0.1.1";

    public static bool HasPayload =>
        typeof(InstallerEngine).Assembly.GetManifestResourceInfo(PayloadResourceName) is not null;

    public static ParsedInstallArguments ParseArguments(IReadOnlyList<string> args)
    {
        var options = new InstallOptions();
        var silent = false;
        var launchSpecified = false;
        string? error = null;

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            var lower = arg.ToLowerInvariant();
            if (lower is "--silent" or "/silent" or "/s")
            {
                silent = true;
            }
            else if (lower == "--no-launch")
            {
                options.LaunchAfterInstall = false;
                launchSpecified = true;
            }
            else if (lower == "--launch")
            {
                options.LaunchAfterInstall = true;
                launchSpecified = true;
            }
            else if (lower == "--no-desktop")
            {
                options.DesktopShortcut = false;
            }
            else if (lower == "--desktop")
            {
                options.DesktopShortcut = true;
            }
            else if (lower == "--no-context-menus")
            {
                options.CreateContextMenus = false;
            }
            else if (lower == "--context-menus")
            {
                options.CreateContextMenus = true;
            }
            else if (lower == "--no-associations")
            {
                options.AssociateArchives = false;
            }
            else if (lower == "--associations")
            {
                options.AssociateArchives = true;
            }
            else if (lower == "--wait-for-pid")
            {
                if (i + 1 >= args.Count)
                {
                    error = "Missing process id after --wait-for-pid.";
                    break;
                }

                if (!int.TryParse(args[++i], out var pid) || pid <= 0)
                {
                    error = "Invalid process id after --wait-for-pid.";
                    break;
                }

                options.WaitForProcessId = pid;
            }
            else if (lower.StartsWith("--wait-for-pid=", StringComparison.Ordinal))
            {
                if (!int.TryParse(arg[15..], out var pid) || pid <= 0)
                {
                    error = "Invalid process id after --wait-for-pid.";
                    break;
                }

                options.WaitForProcessId = pid;
            }
            else if (lower == "--dir")
            {
                if (i + 1 >= args.Count)
                {
                    error = "Missing folder after --dir.";
                    break;
                }

                options.InstallDirectory = args[++i];
            }
            else if (lower.StartsWith("--dir=", StringComparison.Ordinal))
            {
                options.InstallDirectory = arg[6..];
            }
            else if (arg.StartsWith('-') || arg.StartsWith('/'))
            {
                error = $"Unknown setup option: {arg}";
                break;
            }
        }

        options.Silent = silent;
        if (silent && !launchSpecified)
        {
            // Unattended installs should never pop open the app unless explicitly requested.
            options.LaunchAfterInstall = false;
        }

        return new ParsedInstallArguments(options, silent, error);
    }

    public static InstallResult Install(InstallOptions options, IProgress<string>? progress)
    {
        if (!HasPayload)
        {
            return new InstallResult(false, "This installer has no embedded payload. Build it with tools/build-installer.ps1.");
        }

        string target;
        try
        {
            target = ValidateInstallDirectory(options.InstallDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return new InstallResult(false, ex.Message);
        }

        var installedExe = InstallLayout.InstalledExePath(target);
        var tempDir = Path.Combine(Path.GetTempPath(), "NullZipSetup-" + Guid.NewGuid().ToString("N"));

        try
        {
            if (options.WaitForProcessId is > 0)
            {
                WaitForProcessExit(options.WaitForProcessId.Value, TimeSpan.FromSeconds(30));

                // The old app may still be tearing down when the wait finishes. Give the process
                // list a short grace period to catch up before treating NullZip as still running.
                var graceDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                while (HasRunningInstances() && DateTime.UtcNow < graceDeadline)
                {
                    Thread.Sleep(150);
                }
            }

            progress?.Report("Checking for running NullZip windows…");
            if (HasRunningInstances())
            {
                return new InstallResult(false, "NullZip is running. Close it, then run setup again.");
            }

            progress?.Report("Unpacking NullZip…");
            Directory.CreateDirectory(tempDir);
            using (var payload = typeof(InstallerEngine).Assembly.GetManifestResourceStream(PayloadResourceName)
                       ?? throw new InvalidOperationException("The installer payload could not be opened."))
            {
                ZipFile.ExtractToDirectory(payload, tempDir, overwriteFiles: true);
            }

            var extractedExe = InstallLayout.InstalledExePath(tempDir);
            if (!File.Exists(extractedExe))
            {
                return new InstallResult(false, "The installer payload is incomplete (NullZip.exe was not found).");
            }

            if (!File.Exists(ShellDefinitions.ShellExtensionPath(extractedExe)))
            {
                return new InstallResult(false, "The installer payload is incomplete (NullZip.Shell.dll was not found).");
            }

            progress?.Report("Copying files…");
            if (Directory.Exists(target) && File.Exists(installedExe))
            {
                try
                {
                    Directory.Delete(target, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Explorer may still have the previous NullZip.Shell.dll loaded. Copy over the
                    // existing folder; CopyFileIntoInstall handles the locked shell handler below.
                }
            }

            Directory.CreateDirectory(target);
            CopyDirectory(tempDir, target);

            if (!File.Exists(installedExe))
            {
                return new InstallResult(false, "NullZip.exe could not be copied to the install folder.");
            }

            if (!File.Exists(ShellDefinitions.ShellExtensionPath(installedExe)))
            {
                return new InstallResult(false, "NullZip.Shell.dll could not be copied to the install folder.");
            }

            progress?.Report("Updating Explorer integration…");
            RunMaintenance(installedExe, options.CreateContextMenus ? "--register-shell" : "--unregister-shell");
            RunMaintenance(installedExe, options.AssociateArchives ? "--register-associations" : "--unregister-associations");

            progress?.Report("Creating shortcuts…");
            CreateShortcuts(target, installedExe, options);

            progress?.Report("Registering NullZip in Apps & features…");
            WriteUninstallEntry(target, installedExe);

            if (options.LaunchAfterInstall)
            {
                progress?.Report("Launching NullZip…");
                LaunchInstalled(target, installedExe);
            }

            progress?.Report("NullZip is installed.");
            CleanupParkedFiles();
            return new InstallResult(true, "NullZip is installed for this Windows account.", installedExe);
        }
        catch (Exception ex)
        {
            return new InstallResult(false, FriendlyError(ex));
        }
        finally
        {
            CleanupParkedFiles();
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch
            {
                // Temporary files are cleaned up by Windows eventually.
            }
        }
    }

    private static void CleanupParkedFiles()
    {
        foreach (var parked in parkedFilesToCleanup)
        {
            try
            {
                if (File.Exists(parked))
                {
                    File.Delete(parked);
                }
            }
            catch
            {
                try
                {
                    MoveFileExW(parked, null, MoveFileDelayUntilReboot);
                }
                catch
                {
                    // Explorer releases the old mapping when it exits; a stale .old file is harmless.
                }
            }
        }

        parkedFilesToCleanup.Clear();
    }

    public static string GetDefaultDirectory() => new InstallOptions().InstallDirectory;

    private static bool HasRunningInstances()
    {
        var running = Process.GetProcessesByName(InstallLayout.AppName);
        try
        {
            return running.Length > 0;
        }
        finally
        {
            foreach (var process in running)
            {
                process.Dispose();
            }
        }
    }

    private static void WaitForProcessExit(int processId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            Process? process = null;
            try
            {
                process = Process.GetProcessById(processId);
                if (process.HasExited)
                {
                    return;
                }

                if (!string.Equals(process.ProcessName, InstallLayout.AppName, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
            catch (ArgumentException)
            {
                return;
            }
            catch (InvalidOperationException)
            {
                // The process is mid-shutdown; keep polling until it is gone.
            }
            catch (Win32Exception)
            {
                // Transient while the process is terminating.
            }
            finally
            {
                process?.Dispose();
            }

            Thread.Sleep(100);
        }
    }

    private static string ValidateInstallDirectory(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new ArgumentException("Choose an install folder.");
        }

        string full;
        try
        {
            full = Path.GetFullPath(raw.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException("That install folder is not a valid path.");
        }

        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full.TrimEnd('\\', '/'), root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Choose a folder for NullZip rather than a drive root.");
        }

        if (full.Length <= 3)
        {
            throw new ArgumentException("Choose a folder for NullZip rather than a drive root.");
        }

        var installedExe = InstallLayout.InstalledExePath(full);
        if (Directory.Exists(full) && !File.Exists(installedExe))
        {
            var hasEntries = Directory.EnumerateFileSystemEntries(full).Any();
            if (hasEntries)
            {
                throw new ArgumentException("That folder already contains files. Choose an empty or new folder so setup doesn't overwrite them.");
            }
        }

        return full;
    }

    private static readonly List<string> parkedFilesToCleanup = new();

    private static void CopyDirectory(string source, string destination)
    {
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            CopyFileIntoInstall(file, target);
        }
    }

    private static void CopyFileIntoInstall(string source, string target)
    {
        try
        {
            File.Copy(source, target, overwrite: true);
        }
        catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) &&
                                   File.Exists(target) &&
                                   IsShellExtensionFile(source))
        {
            // A loaded Explorer shell-extension DLL can be renamed even while another process has
            // it mapped. Park the old copy outside the install folder when possible, place the new
            // one at the expected path, then delete the parked file now or on the next reboot.
            var tempParked = Path.Combine(Path.GetTempPath(), $"NullZip.Shell.{Guid.NewGuid():N}.old.dll");
            string parked;
            try
            {
                File.Move(target, tempParked);
                parked = tempParked;
            }
            catch
            {
                parked = target + ".old-" + Guid.NewGuid().ToString("N")[..8];
                File.Move(target, parked);
            }

            try
            {
                File.Copy(source, target, overwrite: false);
            }
            catch
            {
                try
                {
                    File.Move(parked, target, overwrite: true);
                }
                catch
                {
                    // Best effort rollback.
                }

                throw;
            }

            parkedFilesToCleanup.Add(parked);
        }
    }

    private static bool IsShellExtensionFile(string path) =>
        string.Equals(Path.GetFileName(path), ShellDefinitions.ShellExtensionFileName, StringComparison.OrdinalIgnoreCase);

    private static void RunMaintenance(string installedExe, string flag)
    {
        var start = new ProcessStartInfo(installedExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(installedExe) ?? string.Empty
        };
        start.ArgumentList.Add(flag);

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("NullZip could not start its maintenance helper.");
        if (!process.WaitForExit(30000))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Ignore.
            }

            throw new InvalidOperationException("NullZip timed out while updating Explorer integration.");
        }

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException("Windows blocked the Explorer integration update. Try running setup again as this user.");
        }
    }

    private static void CreateShortcuts(string installDirectory, string installedExe, InstallOptions options)
    {
        var startMenu = InstallLayout.StartMenuShortcutPath(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        CreateShortcut(startMenu, installedExe, installDirectory);

        var desktop = InstallLayout.DesktopShortcutPath(
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        if (options.DesktopShortcut)
        {
            CreateShortcut(desktop, installedExe, installDirectory);
        }
        else if (File.Exists(desktop))
        {
            File.Delete(desktop);
        }
    }

    private static void CreateShortcut(string shortcutPath, string targetPath, string workingDirectory)
    {
        var directory = Path.GetDirectoryName(shortcutPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("The Windows shortcut helper is unavailable.");
        object? shell = null;
        object? shortcut = null;
        try
        {
            shell = Activator.CreateInstance(shellType)
                ?? throw new InvalidOperationException("The Windows shortcut helper could not be created.");
            dynamic dynamicShell = shell;
            shortcut = dynamicShell.CreateShortcut(shortcutPath);
            dynamic dynamicShortcut = shortcut;
            dynamicShortcut.TargetPath = targetPath;
            dynamicShortcut.WorkingDirectory = workingDirectory;
            dynamicShortcut.IconLocation = targetPath + ",0";
            dynamicShortcut.Description = "NullZip Archive Studio";
            dynamicShortcut.Save();
        }
        finally
        {
            if (shortcut is not null)
            {
                Marshal.FinalReleaseComObject(shortcut);
            }

            if (shell is not null)
            {
                Marshal.FinalReleaseComObject(shell);
            }
        }
    }

    private static void WriteUninstallEntry(string installDirectory, string installedExe)
    {
        long totalBytes = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(installDirectory, "*", SearchOption.AllDirectories))
            {
                totalBytes += new FileInfo(file).Length;
            }
        }
        catch
        {
            // Estimated size is informational.
        }

        using var key = Registry.CurrentUser.CreateSubKey(ShellDefinitions.UninstallKey, writable: true)
            ?? throw new InvalidOperationException("The uninstall registry entry could not be created.");
        key.SetValue("DisplayName", "NullZip", RegistryValueKind.String);
        key.SetValue("DisplayVersion", Version, RegistryValueKind.String);
        key.SetValue("Publisher", "Spandan Bole", RegistryValueKind.String);
        key.SetValue("DisplayIcon", installedExe + ",0", RegistryValueKind.String);
        key.SetValue("InstallLocation", installDirectory, RegistryValueKind.String);
        key.SetValue("UninstallString", ShellDefinitions.UninstallCommand(installedExe), RegistryValueKind.String);
        key.SetValue("QuietUninstallString", ShellDefinitions.QuietUninstallCommand(installedExe), RegistryValueKind.String);
        key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"), RegistryValueKind.String);
        key.SetValue("URLInfoAbout", "https://github.com/Spandan-0230/NullZip", RegistryValueKind.String);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("EstimatedSize", (int)Math.Max(1, totalBytes / 1024), RegistryValueKind.DWord);
    }

    private static void LaunchInstalled(string installDirectory, string installedExe)
    {
        try
        {
            Process.Start(new ProcessStartInfo(installedExe)
            {
                UseShellExecute = true,
                WorkingDirectory = installDirectory
            });
        }
        catch
        {
            // Launching is optional; installation itself succeeded.
        }
    }

    private static string FriendlyError(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "Windows denied access to that folder. Choose a folder under your user profile.",
        IOException io when io.Message.Contains("being used", StringComparison.OrdinalIgnoreCase)
            => "A file in the install folder is in use. Close NullZip or restart Windows Explorer, then try again.",
        IOException => "Setup could not write the application files. Close NullZip and try again.",
        _ => "Setup could not finish: " + ex.Message
    };
}
