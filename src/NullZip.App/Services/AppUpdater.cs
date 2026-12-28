using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using NullZip.App.Infrastructure;
using NullZip.App.ViewModels;
using NullZip.Core.Integration;

namespace NullZip.App.Services;

public enum UpdateState
{
    Idle,
    Checking,
    UpToDate,
    Available,
    Downloading,
    ReadyToInstall,
    Installing,
    Failed
}

/// <summary>
/// Checks GitHub Releases for a newer installer, downloads and verifies it, then hands off to
/// the silent installer once no archive jobs are running. All work is best-effort and never
/// interrupts an active job.
/// </summary>
public sealed class AppUpdater : ObservableObject, IDisposable
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan PeriodicInterval = TimeSpan.FromHours(6);

    private readonly MainViewModel _main;
    private readonly HttpClient _http;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _startupTimer;
    private CancellationTokenSource? _operationCts;
    private UpdateState _state = UpdateState.Idle;
    private string _statusText = string.Empty;
    private UpdateReleaseInfo? _pendingRelease;
    private string? _downloadedInstallerPath;
    private bool _busy;
    private bool _installing;
    private bool _disposed;

    public AppUpdater(MainViewModel main)
    {
        _main = main;
        CurrentVersion = ResolveCurrentVersion();
        _http = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AutomaticDecompression = DecompressionMethods.All
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"NullZip/{CurrentVersion}");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        _timer = new DispatcherTimer { Interval = PeriodicInterval };
        _timer.Tick += (_, _) =>
        {
            if (AppServices.Settings.AutomaticUpdates)
            {
                _ = CheckForUpdatesAsync(manual: false);
            }
        };

        _startupTimer = new DispatcherTimer { Interval = StartupDelay };
        _startupTimer.Tick += (_, _) =>
        {
            _startupTimer.Stop();
            if (AppServices.Settings.AutomaticUpdates)
            {
                _ = CheckForUpdatesAsync(manual: false);
            }
        };

        CheckNowCommand = new AsyncRelayCommand(() => CheckForUpdatesAsync(manual: true), () => !_busy && !_disposed);
        CleanupStaleDownloads();
        ResetStatus();
    }

    public AppVersion CurrentVersion { get; }
    public string CurrentVersionText => CurrentVersion.ToString();
    public UpdateState State => _state;
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public string? AvailableVersionText => _pendingRelease?.Version.ToString();
    public bool IsBusy => _busy;
    public bool IsInstalling => _installing;
    public AsyncRelayCommand CheckNowCommand { get; }

    public void StartAutomatic()
    {
        if (_disposed || !AppServices.Settings.AutomaticUpdates)
        {
            return;
        }

        _timer.Start();
        _startupTimer.Start();
    }

    public void OnAutomaticSettingChanged()
    {
        if (_disposed || _installing)
        {
            return;
        }

        if (AppServices.Settings.AutomaticUpdates)
        {
            ResetStatusIfIdle();
            _timer.Start();
            _ = CheckForUpdatesAsync(manual: false);
        }
        else
        {
            _timer.Stop();
            _startupTimer.Stop();
            if (_state is UpdateState.Checking or UpdateState.Downloading)
            {
                _operationCts?.Cancel();
            }
            else if (_state is UpdateState.ReadyToInstall or UpdateState.Available)
            {
                // Turning automatic updates off cancels a queued automatic install; the cached
                // installer is discarded on the next launch.
                _pendingRelease = null;
                _downloadedInstallerPath = null;
                ResetStatus();
            }
            else if (_state is UpdateState.Idle or UpdateState.UpToDate or UpdateState.Failed)
            {
                ResetStatus();
            }
        }
    }

    public void NotifyJobsChanged()
    {
        if (_disposed || _state != UpdateState.ReadyToInstall || _installing)
        {
            return;
        }

        if (!HasRunningOrQueuedJobs())
        {
            _ = ApplyPendingUpdateAsync();
        }
    }

    public async Task CheckForUpdatesAsync(bool manual)
    {
        if (_disposed || _busy || _installing)
        {
            return;
        }

        if (!manual && !AppServices.Settings.AutomaticUpdates)
        {
            return;
        }

        _busy = true;
        RaiseBusyChanged();
        _operationCts?.Dispose();
        _operationCts = new CancellationTokenSource();
        var token = _operationCts.Token;

        try
        {
            SetState(UpdateState.Checking, "Checking GitHub Releases for a new version...");

            UpdateReleaseInfo? release;
            try
            {
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                requestTimeout.CancelAfter(TimeSpan.FromSeconds(20));
                using var request = new HttpRequestMessage(HttpMethod.Get, UpdateReleaseParser.LatestReleaseApiUrl);
                request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestTimeout.Token);
                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpRequestException($"GitHub Releases returned {(int)response.StatusCode}.");
                }

                var json = await response.Content.ReadAsStringAsync(requestTimeout.Token);
                release = UpdateReleaseParser.ParseLatestRelease(
                    json,
                    CurrentVersion,
                    UpdateReleaseParser.ArchitectureFromProcess());
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                throw new UpdateCheckException("GitHub Releases took too long to respond. Check your connection and try again.", ex);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or System.Text.Json.JsonException)
            {
                throw new UpdateCheckException("GitHub Releases could not be reached. Check your connection and try again.", ex);
            }

            if (release is null)
            {
                _pendingRelease = null;
                _downloadedInstallerPath = null;
                SetState(UpdateState.UpToDate, $"NullZip {CurrentVersionText} is the latest release.");
                if (manual)
                {
                    _main.ShowToast("NullZip is up to date", $"Version {CurrentVersionText} is the latest release.", "IconCheck");
                }
                return;
            }

            if (!IsInstalledLocation())
            {
                _pendingRelease = release;
                SetState(
                    UpdateState.Available,
                    $"NullZip {release.Version} is available on GitHub Releases. Download it manually to update this development copy.");
                if (manual)
                {
                    _main.ShowToast("Update available", $"NullZip {release.Version} is available on GitHub Releases.", "IconInfo");
                }
                return;
            }

            await DownloadAndVerifyAsync(release, token);
            _pendingRelease = release;
            if (token.IsCancellationRequested)
            {
                return;
            }

            if (HasRunningOrQueuedJobs())
            {
                SetState(
                    UpdateState.ReadyToInstall,
                    $"NullZip {release.Version} is downloaded and will install when active jobs finish.");
            }
            else
            {
                await ApplyPendingUpdateAsync();
            }
        }
        catch (OperationCanceledException)
        {
            if (!_disposed && _state != UpdateState.Installing)
            {
                ResetStatus();
            }
        }
        catch (UpdateVerificationException ex)
        {
            SetState(UpdateState.Failed, ex.Message);
            if (manual)
            {
                _main.ShowToast("Update download failed", "The downloaded installer could not be verified. Try again later.", "IconInfo");
            }
        }
        catch (UpdateCheckException ex)
        {
            SetState(UpdateState.Failed, ex.Message);
            if (manual)
            {
                _main.ShowToast("Update check failed", ex.Message, "IconInfo");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException)
        {
            SetState(UpdateState.Failed, "The update could not be downloaded. Check your connection and try again.");
            if (manual)
            {
                _main.ShowToast("Update download failed", "Check your connection and try again.", "IconInfo");
            }
        }
        catch (Exception)
        {
            SetState(UpdateState.Failed, "Couldn't check for updates. Check your connection and try again.");
            if (manual)
            {
                _main.ShowToast("Update check failed", "Something went wrong while checking GitHub Releases.", "IconInfo");
            }
        }
        finally
        {
            _busy = false;
            RaiseBusyChanged();
        }
    }

    private async Task DownloadAndVerifyAsync(UpdateReleaseInfo release, CancellationToken token)
    {
        var architecture = UpdateReleaseParser.ArchitectureFromProcess();
        var updatesDirectory = InstallLayout.UpdatesDirectory(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        var targetPath = Path.Combine(updatesDirectory, $"NullZipSetup-{release.Version}-{architecture}.exe");
        var tempPath = targetPath + ".part";

        if (File.Exists(targetPath) &&
            UpdatePackageValidator.Validate(targetPath, release, architecture, out _) is null)
        {
            _downloadedInstallerPath = targetPath;
            return;
        }

        Directory.CreateDirectory(updatesDirectory);
        SetState(UpdateState.Downloading, $"Downloading NullZip {release.Version}... 0%");

        IProgress<double> progress = new Progress<double>(value =>
        {
            if (!_disposed && _state == UpdateState.Downloading)
            {
                var percent = Math.Clamp(value, 0, 100);
                StatusText = $"Downloading NullZip {release.Version}... {percent:0}%";
            }
        });

        try
        {
            await Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, release.Asset.DownloadUrl);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                var total = response.Content.Headers.ContentLength is > 0
                    ? response.Content.Headers.ContentLength.Value
                    : release.Asset.SizeBytes;
                var buffer = new byte[128 * 1024];
                long written = 0;
                long lastReported = -1;

                await using (var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
                await using (var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, buffer.Length, useAsync: true))
                {
                    while (true)
                    {
                        var read = await input.ReadAsync(buffer, token).ConfigureAwait(false);
                        if (read == 0)
                        {
                            break;
                        }

                        await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                        written += read;
                        if (total > 0)
                        {
                            var percent = (long)Math.Floor(written * 100.0 / total);
                            if (percent != lastReported)
                            {
                                lastReported = percent;
                                progress.Report(percent);
                            }
                        }
                    }
                }

                if (token.IsCancellationRequested)
                {
                    throw new OperationCanceledException(token);
                }

                var error = UpdatePackageValidator.Validate(tempPath, release, architecture, out _);
                if (error is not null)
                {
                    throw new UpdateVerificationException(error);
                }

                File.Move(tempPath, targetPath, overwrite: true);
            }, token).ConfigureAwait(true);

            _downloadedInstallerPath = targetPath;
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // A stale .part file is harmless and cleaned up on the next start.
            }
        }
    }

    private async Task ApplyPendingUpdateAsync()
    {
        if (_disposed || _installing || _pendingRelease is null || _downloadedInstallerPath is null)
        {
            return;
        }

        if (HasRunningOrQueuedJobs())
        {
            SetState(
                UpdateState.ReadyToInstall,
                $"NullZip {_pendingRelease.Version} is downloaded and will install when active jobs finish.");
            return;
        }

        if (!File.Exists(_downloadedInstallerPath))
        {
            SetState(UpdateState.Failed, "The downloaded update is no longer available. Check for updates again.");
            return;
        }

        _installing = true;
        SetState(UpdateState.Installing, $"Installing NullZip {_pendingRelease.Version} and restarting...");
        _main.ShowToast("Updating NullZip", $"Restarting with version {_pendingRelease.Version}", "IconBolt");
        Raise(nameof(IsInstalling));

        try
        {
            // Give the toast a moment to paint before the window closes and reappears.
            await Task.Delay(900);
            if (HasRunningOrQueuedJobs())
            {
                _installing = false;
                Raise(nameof(IsInstalling));
                SetState(
                    UpdateState.ReadyToInstall,
                    $"NullZip {_pendingRelease.Version} is downloaded and will install when active jobs finish.");
                return;
            }

            var installDirectory = Path.GetDirectoryName(Environment.ProcessPath ?? string.Empty);
            if (string.IsNullOrWhiteSpace(installDirectory))
            {
                throw new InvalidOperationException("The install folder could not be determined.");
            }

            var desktopShortcut = File.Exists(InstallLayout.DesktopShortcutPath(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)));
            var args = UpdateInstallerArguments.Build(
                installDirectory,
                desktopShortcut,
                ShellIntegration.IsContextMenusInstalled(),
                ShellIntegration.IsAssociationsInstalled(),
                launchAfterInstall: true,
                Environment.ProcessId);

            var start = new ProcessStartInfo(_downloadedInstallerPath)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(_downloadedInstallerPath) ?? Path.GetTempPath()
            };
            foreach (var arg in args)
            {
                start.ArgumentList.Add(arg);
            }

            var process = Process.Start(start);
            if (process is null)
            {
                throw new InvalidOperationException("The installer could not be started.");
            }

            process.Dispose();
            LogUpdateEvent($"Launched installer {Path.GetFileName(_downloadedInstallerPath)} for version {_pendingRelease.Version}.");
            Application.Current?.Shutdown();
        }
        catch (Exception ex)
        {
            LogUpdateEvent("Update launch failed: " + ex);
            _installing = false;
            Raise(nameof(IsInstalling));
            SetState(UpdateState.Failed, "The update could not start. Check for updates again or download the installer from GitHub Releases.");
            _main.ShowToast("Update not started", "Download the latest installer from GitHub Releases.", "IconInfo");
        }
    }

    private bool HasRunningOrQueuedJobs() =>
        AppServices.Jobs.Jobs.Any(job => job.IsActive || job.IsQueued);

    private bool IsInstalledLocation()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
            {
                return false;
            }

            using var key = Registry.CurrentUser.OpenSubKey(ShellDefinitions.UninstallKey);
            if (key?.GetValue("InstallLocation") is not string location || string.IsNullOrWhiteSpace(location))
            {
                return false;
            }

            var exeDirectory = Path.GetFullPath(Path.GetDirectoryName(exePath) ?? string.Empty)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var installDirectory = Path.GetFullPath(location)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(exeDirectory, installDirectory, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private void CleanupStaleDownloads()
    {
        try
        {
            var directory = InstallLayout.UpdatesDirectory(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            if (!Directory.Exists(directory))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(directory))
            {
                try
                {
                    File.Delete(file);
                }
                catch
                {
                    // The installer may still be exiting after handing off to the new app.
                }
            }
        }
        catch
        {
            // Cache cleanup is best-effort.
        }
    }

    private static void LogUpdateEvent(string message)
    {
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NullZip",
                "logs");
            Directory.CreateDirectory(directory);
            File.AppendAllText(
                Path.Combine(directory, "update.log"),
                $"[{DateTime.Now:O}] {message}{Environment.NewLine}");
        }
        catch
        {
            // Logging must never interfere with updating.
        }
    }

    private void SetState(UpdateState state, string statusText)
    {
        _state = state;
        StatusText = statusText;
        Raise(nameof(State));
        Raise(nameof(AvailableVersionText));
    }

    private void ResetStatus()
    {
        if (AppServices.Settings.AutomaticUpdates)
        {
            SetState(
                UpdateState.Idle,
                $"Automatic updates are on. NullZip {CurrentVersionText} checks GitHub Releases for new versions.");
        }
        else
        {
            SetState(
                UpdateState.Idle,
                $"Automatic updates are off. NullZip {CurrentVersionText} is installed; use Check for updates to look for a new release.");
        }
    }

    private void ResetStatusIfIdle()
    {
        if (_state is UpdateState.Idle or UpdateState.UpToDate or UpdateState.Failed)
        {
            ResetStatus();
        }
    }

    private void RaiseBusyChanged()
    {
        Raise(nameof(IsBusy));
        CheckNowCommand.RaiseCanExecuteChanged();
    }

    private static AppVersion ResolveCurrentVersion()
    {
        var assembly = Assembly.GetEntryAssembly() ?? typeof(AppUpdater).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (AppVersion.TryParse(informational, out var parsed))
        {
            return parsed;
        }

        var version = assembly.GetName().Version;
        return version is null
            ? new AppVersion(0, 1, 0)
            : new AppVersion(Math.Max(0, version.Major), Math.Max(0, version.Minor), Math.Max(0, version.Build));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        _startupTimer.Stop();
        try
        {
            _operationCts?.Cancel();
            _operationCts?.Dispose();
        }
        catch
        {
            // Cancellation during shutdown is best-effort.
        }

        _operationCts = null;
        _http.Dispose();
    }

    private sealed class UpdateCheckException : Exception
    {
        public UpdateCheckException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    private sealed class UpdateVerificationException : Exception
    {
        public UpdateVerificationException(string message)
            : base(message)
        {
        }
    }
}
