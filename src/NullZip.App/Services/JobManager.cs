using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using NullZip.App.Infrastructure;
using NullZip.Core.Power;
using NullZip.Core.Worker;

namespace NullZip.App.Services;

public enum JobKind
{
    Create,
    Extract,
    Test
}

public enum JobStatus
{
    Queued,
    Running,
    Paused,
    Completed,
    Failed,
    Cancelled
}

public sealed class JobItem : ObservableObject
{
    private JobStatus _status = JobStatus.Queued;
    private double _percent;
    private string _phase = "Queued";
    private string _currentFile = string.Empty;
    private long _bytesDone;
    private long _bytesTotal;
    private int _entriesDone;
    private int _entriesTotal;
    private double _bytesPerSecond;
    private double _etaSeconds;
    private string? _message;
    private string? _outputPath;
    private long _elapsedMs;
    private long _inputBytes;
    private long _outputBytes;
    private int _entries;
    private int _skipped;
    private double _ratio;
    private string _powerSummary;

    public JobItem(WorkerRequest request, string title, string subtitle, PowerPlan powerPlan)
    {
        Request = request;
        Title = title;
        Subtitle = subtitle;
        PowerPlan = powerPlan;
        _powerSummary = powerPlan.Summary;
        Kind = request.Operation switch
        {
            WorkerOperation.Create => JobKind.Create,
            WorkerOperation.Extract => JobKind.Extract,
            _ => JobKind.Test
        };
    }

    public Guid Id { get; } = Guid.NewGuid();
    public JobKind Kind { get; }
    public WorkerRequest Request { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public PowerPlan PowerPlan { get; }
    public DateTime CreatedAt { get; } = DateTime.Now;
    public DateTime? StartedAt { get; internal set; }
    public DateTime? FinishedAt { get; internal set; }

    public JobStatus Status
    {
        get => _status;
        internal set
        {
            if (Set(ref _status, value))
            {
                Raise(nameof(StatusLabel));
                Raise(nameof(IsActive));
                Raise(nameof(IsFinished));
                Raise(nameof(CanPause));
                Raise(nameof(CanResume));
                Raise(nameof(CanCancel));
                Raise(nameof(CanRemove));
                Raise(nameof(IsRunning));
                Raise(nameof(IsQueued));
                Raise(nameof(IsFailed));
                Raise(nameof(IsCompleted));
                Raise(nameof(StatusDetail));
            }
        }
    }

    public double Percent
    {
        get => _percent;
        internal set
        {
            if (Set(ref _percent, value))
            {
                Raise(nameof(PercentText));
                Raise(nameof(ProgressSummary));
            }
        }
    }

    public string Phase
    {
        get => _phase;
        internal set => Set(ref _phase, value);
    }

    public string CurrentFile
    {
        get => _currentFile;
        internal set => Set(ref _currentFile, value);
    }

    public long BytesDone
    {
        get => _bytesDone;
        internal set
        {
            if (Set(ref _bytesDone, value))
            {
                Raise(nameof(ProgressSummary));
            }
        }
    }

    public long BytesTotal
    {
        get => _bytesTotal;
        internal set
        {
            if (Set(ref _bytesTotal, value))
            {
                Raise(nameof(ProgressSummary));
            }
        }
    }

    public int EntriesDone
    {
        get => _entriesDone;
        internal set => Set(ref _entriesDone, value);
    }

    public int EntriesTotal
    {
        get => _entriesTotal;
        internal set => Set(ref _entriesTotal, value);
    }

    public double BytesPerSecond
    {
        get => _bytesPerSecond;
        internal set
        {
            if (Set(ref _bytesPerSecond, value))
            {
                Raise(nameof(SpeedText));
            }
        }
    }

    public double EtaSeconds
    {
        get => _etaSeconds;
        internal set
        {
            if (Set(ref _etaSeconds, value))
            {
                Raise(nameof(EtaText));
            }
        }
    }

    public string? Message
    {
        get => _message;
        internal set
        {
            if (Set(ref _message, value))
            {
                Raise(nameof(StatusDetail));
            }
        }
    }

    public string? OutputPath
    {
        get => _outputPath;
        internal set
        {
            if (Set(ref _outputPath, value))
            {
                Raise(nameof(HasOutput));
            }
        }
    }

    public bool HasOutput => !string.IsNullOrWhiteSpace(_outputPath);
    public System.Windows.Media.Geometry? KindIcon => Kind switch
    {
        JobKind.Create => System.Windows.Application.Current?.TryFindResource("IconArchive") as System.Windows.Media.Geometry,
        JobKind.Extract => System.Windows.Application.Current?.TryFindResource("IconExtract") as System.Windows.Media.Geometry,
        _ => System.Windows.Application.Current?.TryFindResource("IconShield") as System.Windows.Media.Geometry
    };

    public long ElapsedMs
    {
        get => _elapsedMs;
        internal set
        {
            if (Set(ref _elapsedMs, value))
            {
                Raise(nameof(ElapsedText));
            }
        }
    }

    public long InputBytes
    {
        get => _inputBytes;
        internal set => Set(ref _inputBytes, value);
    }

    public long OutputBytes
    {
        get => _outputBytes;
        internal set => Set(ref _outputBytes, value);
    }

    public int Entries
    {
        get => _entries;
        internal set => Set(ref _entries, value);
    }

    public int Skipped
    {
        get => _skipped;
        internal set => Set(ref _skipped, value);
    }

    public double Ratio
    {
        get => _ratio;
        internal set => Set(ref _ratio, value);
    }

    public string PowerSummary
    {
        get => _powerSummary;
        internal set => Set(ref _powerSummary, value);
    }

    internal Process? Process { get; set; }
    internal JobObject? JobObject { get; set; }
    internal bool CancelRequested { get; set; }
    internal bool Finalized { get; set; }
    internal string? RequestFile { get; set; }
    internal DateTime LastProgressTick { get; set; }

    public string KindLabel => Kind switch
    {
        JobKind.Create => "COMPRESS",
        JobKind.Extract => "EXTRACT",
        _ => "TEST"
    };

    public string PowerLabel => $"{PowerPlan.Name} · {PowerPlan.CpuPercent}%";

    public bool IsActive => Status is JobStatus.Running or JobStatus.Paused;
    public bool IsFinished => Status is JobStatus.Completed or JobStatus.Failed or JobStatus.Cancelled;
    public bool IsQueued => Status == JobStatus.Queued;
    public bool IsRunning => Status == JobStatus.Running;
    public bool IsFailed => Status == JobStatus.Failed;
    public bool IsCompleted => Status == JobStatus.Completed;
    public bool CanPause => Status == JobStatus.Running;
    public bool CanResume => Status == JobStatus.Paused;
    public bool CanCancel => IsActive;
    public bool CanRemove => IsFinished;

    public string StatusLabel => Status switch
    {
        JobStatus.Queued => "Queued",
        JobStatus.Running => Phase.Equals("Queued", StringComparison.OrdinalIgnoreCase) ? "Starting" : Phase,
        JobStatus.Paused => "Paused",
        JobStatus.Completed => "Completed",
        JobStatus.Failed => "Failed",
        _ => "Cancelled"
    };

    public string StatusDetail => Status switch
    {
        JobStatus.Queued => "Waiting for the current job to finish",
        JobStatus.Running => string.IsNullOrWhiteSpace(CurrentFile) ? PowerSummary : CurrentFile,
        JobStatus.Paused => "Paused — resume when you're ready",
        JobStatus.Completed => Message ?? "Completed",
        JobStatus.Cancelled => "Cancelled — no partial files were kept",
        JobStatus.Failed => Message ?? "The job could not be completed",
        _ => string.Empty
    };

    public string PercentText => Status == JobStatus.Running && BytesTotal <= 0 && Percent < 99.9
        ? "…"
        : $"{Math.Clamp(Percent, 0, 100):0}%";

    public string SpeedText => IsActive && Status != JobStatus.Paused
        ? BytesPerSecond > 1 ? $"{FormatSpeed(BytesPerSecond)}/s" : "—"
        : "—";

    public string EtaText => Status == JobStatus.Running && EtaSeconds > 0.5
        ? FormatDuration(EtaSeconds) + " left"
        : Status == JobStatus.Paused ? "Paused"
        : Status switch
        {
            JobStatus.Completed => ElapsedText,
            JobStatus.Running => BytesTotal > 0 ? "Almost done" : "—",
            _ => "—"
        };

    public string ElapsedText => ElapsedMs <= 0 ? "—" : FormatDuration(ElapsedMs / 1000.0);

    public string ProgressSummary
    {
        get
        {
            if (Status == JobStatus.Queued)
            {
                return Kind == JobKind.Create ? "Ready to compress" : "Ready to extract";
            }

            if (IsFinished)
            {
                var parts = new List<string>();
                if (Entries > 0)
                {
                    parts.Add($"{Entries} {(Entries == 1 ? "entry" : "entries")}");
                }
                if (Kind == JobKind.Create && OutputBytes > 0)
                {
                    parts.Add(PowerPlan.FormatBytes(OutputBytes) + " archive");
                }
                if (InputBytes > 0 && OutputBytes > 0 && Kind == JobKind.Extract)
                {
                    parts.Add(PowerPlan.FormatBytes(OutputBytes) + " written");
                }
                return parts.Count > 0 ? string.Join(" · ", parts) : StatusDetail;
            }

            if (BytesTotal > 0)
            {
                return $"{PowerPlan.FormatBytes(BytesDone)} of {PowerPlan.FormatBytes(BytesTotal)}";
            }
            if (BytesDone > 0)
            {
                return $"{PowerPlan.FormatBytes(BytesDone)} processed";
            }

            return CurrentFile;
        }
    }

    public static string FormatSpeed(double bytesPerSecond)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = bytesPerSecond;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{value:0} {units[unit]}" : $"{value:0.0} {units[unit]}";
    }

    public static string FormatDuration(double seconds)
    {
        if (seconds < 0 || double.IsNaN(seconds) || double.IsInfinity(seconds))
        {
            return "—";
        }
        var span = TimeSpan.FromSeconds(seconds);
        if (span.TotalHours >= 1)
        {
            return $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}";
        }
        return $"{span.Minutes}:{span.Seconds:00}";
    }
}

public sealed class JobManager
{
    private readonly Dispatcher _dispatcher;
    private readonly object _gate = new();
    private bool _pumping;

    public JobManager()
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
    }

    public ObservableCollection<JobItem> Jobs { get; } = [];

    public event Action<JobItem>? JobFinished;
    public event Action? StateChanged;

    public JobItem Enqueue(WorkerRequest request, string title, string subtitle, PowerMode mode)
    {
        var plan = PowerPlanner.Create(mode);
        request.PowerMode = mode.ToString();
        var job = new JobItem(request, title, subtitle, plan);
        OnUi(() =>
        {
            Jobs.Add(job);
            StateChanged?.Invoke();
        });

        _ = EnsurePumpAsync();
        return job;
    }

    public void Pause(JobItem job)
    {
        if (job.Status != JobStatus.Running || job.Process is null)
        {
            return;
        }

        SendCommand(job, WorkerCommands.Pause);
        job.Status = JobStatus.Paused;
        StateChanged?.Invoke();
    }

    public void Resume(JobItem job)
    {
        if (job.Status != JobStatus.Paused || job.Process is null)
        {
            return;
        }

        SendCommand(job, WorkerCommands.Resume);
        job.Status = JobStatus.Running;
        StateChanged?.Invoke();
    }

    public void Cancel(JobItem job)
    {
        if (job.IsFinished)
        {
            return;
        }

        if (job.Status == JobStatus.Queued)
        {
            job.Status = JobStatus.Cancelled;
            job.Phase = "Cancelled";
            job.Message = "Cancelled before starting";
            job.FinishedAt = DateTime.Now;
            OnUi(() =>
            {
                StateChanged?.Invoke();
                JobFinished?.Invoke(job);
            });
            return;
        }

        job.CancelRequested = true;
        SendCommand(job, WorkerCommands.Cancel);
        try
        {
            if (job.Process is { HasExited: false })
            {
                // If the worker is paused it wakes from Cancel inside the control loop.
                job.Process.CancelOutputRead();
            }
        }
        catch
        {
            // Ignore pipe teardown races.
        }
    }

    public void Remove(JobItem job)
    {
        if (!job.IsFinished)
        {
            return;
        }

        OnUi(() =>
        {
            Jobs.Remove(job);
            StateChanged?.Invoke();
        });
    }

    public void ClearFinished()
    {
        OnUi(() =>
        {
            foreach (var job in Jobs.Where(j => j.IsFinished).ToList())
            {
                Jobs.Remove(job);
            }
            StateChanged?.Invoke();
        });
    }

    private async Task EnsurePumpAsync()
    {
        lock (_gate)
        {
            if (_pumping)
            {
                return;
            }
            _pumping = true;
        }

        try
        {
            while (true)
            {
                // Must read the queue synchronously: after the first job this loop resumes on
                // a worker thread, where an async BeginInvoke would leave `next` null and
                // strand every remaining queued job.
                var next = OnUiSync(() => Jobs.FirstOrDefault(j => j.Status == JobStatus.Queued));
                if (next is null)
                {
                    return;
                }

                await RunJobAsync(next).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_gate)
            {
                _pumping = false;
            }

            // A job could have been queued between the last check and clearing the flag.
            if (OnUiSync(() => Jobs.Any(j => j.Status == JobStatus.Queued)))
            {
                _ = EnsurePumpAsync();
            }
        }
    }

    private async Task RunJobAsync(JobItem job)
    {
        var workerPath = WorkerLocator.Resolve();
        if (workerPath is null)
        {
            FinalizeOnUi(job, ok: false, cancelled: false, "The NullZip worker component is missing. Reinstall the app to repair it.");
            return;
        }

        string? requestFile = null;
        Process? process = null;
        try
        {
            var requestDirectory = Path.Combine(Path.GetTempPath(), "NullZip", "requests");
            Directory.CreateDirectory(requestDirectory);
            requestFile = Path.Combine(requestDirectory, $"{job.Id:N}.json");
            await File.WriteAllTextAsync(requestFile, JsonSerializer.Serialize(job.Request, WorkerJson.Options)).ConfigureAwait(false);
            job.RequestFile = requestFile;

            var startInfo = new ProcessStartInfo(workerPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(workerPath)!
            };
            startInfo.ArgumentList.Add(requestFile);

            process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            var jobObject = new JobObject(job.PowerPlan.MemoryBudgetBytes);
            job.Process = process;
            job.JobObject = jobObject;
            // Update bound job state and notify listeners on the UI thread: raising command
            // CanExecuteChanged off-thread makes WPF throw an invalid cross-thread access error.
            _dispatcher.Invoke(() =>
            {
                job.StartedAt = DateTime.Now;
                job.LastProgressTick = DateTime.UtcNow;
                job.Status = JobStatus.Running;
                job.Phase = "Starting";
                StateChanged?.Invoke();
            });

            if (!process.Start())
            {
                throw new InvalidOperationException("The worker process could not be started.");
            }

            jobObject.TryAssign(process);

            var stderr = new StringBuilder();
            var stderrTask = Task.Run(async () =>
            {
                try
                {
                    while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
                    {
                        if (stderr.Length < 4000)
                        {
                            stderr.AppendLine(line);
                        }
                    }
                }
                catch
                {
                    // Diagnostics only.
                }
            });

            var readTask = Task.Run(async () =>
            {
                try
                {
                    while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
                    {
                        HandleWorkerLine(job, line);
                    }
                }
                catch
                {
                    // Stream closed while cancelling.
                }
            });

            await process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAny(Task.WhenAll(readTask, stderrTask), Task.Delay(3000)).ConfigureAwait(false);
            var exitCode = process.ExitCode;
            var errorText = stderr.ToString().Trim();

            OnUi(() =>
            {
                if (job.Finalized)
                {
                    return;
                }

                if (job.CancelRequested)
                {
                    FinalizeCore(job, ok: false, cancelled: true, "Cancelled — no partial files were kept");
                }
                else
                {
                    var detail = errorText.Length > 0
                        ? errorText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Last()
                        : $"The worker stopped unexpectedly (exit code {exitCode}).";
                    FinalizeCore(job, ok: false, cancelled: false, detail);
                }
            });
        }
        catch (Exception ex)
        {
            OnUi(() =>
            {
                if (!job.Finalized)
                {
                    var cancelled = job.CancelRequested || ex is OperationCanceledException;
                    FinalizeCore(job, ok: false, cancelled, cancelled ? "Cancelled" : ex.Message);
                }
            });
        }
        finally
        {
            try
            {
                process?.Dispose();
            }
            catch
            {
                // Ignore.
            }

            try
            {
                job.JobObject?.Dispose();
            }
            catch
            {
                // Ignore.
            }

            job.Process = null;
            job.JobObject = null;
            if (requestFile is not null)
            {
                try
                {
                    File.Delete(requestFile);
                }
                catch
                {
                    // Temp cleanup is best-effort.
                }
            }
        }
    }

    private void HandleWorkerLine(JobItem job, string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        WorkerEvent? workerEvent;
        try
        {
            workerEvent = JsonSerializer.Deserialize<WorkerEvent>(line, WorkerJson.Options);
        }
        catch
        {
            return;
        }

        if (workerEvent is null)
        {
            return;
        }

        OnUi(() =>
        {
            if (job.Finalized)
            {
                return;
            }

            switch (workerEvent.Type)
            {
                case "progress":
                    ApplyProgress(job, workerEvent);
                    break;
                case "result":
                    ApplyResult(job, workerEvent);
                    break;
                case "error":
                    FinalizeCore(job, ok: false, cancelled: false, workerEvent.Message ?? "The job failed.");
                    break;
            }
        });
    }

    private static void ApplyProgress(JobItem job, WorkerEvent e)
    {
        job.LastProgressTick = DateTime.UtcNow;
        job.Phase = e.Phase ?? job.Phase;
        if (e.CurrentFile is not null) job.CurrentFile = e.CurrentFile;
        job.BytesDone = e.BytesDone;
        job.BytesTotal = e.BytesTotal;
        job.EntriesDone = e.EntriesDone;
        job.EntriesTotal = e.EntriesTotal;
        // Never let the UI jump backwards (Solid archives can report estimates).
        if (e.Percent >= job.Percent || e.Percent >= 99.9)
        {
            job.Percent = Math.Clamp(e.Percent, 0, 100);
        }
        job.BytesPerSecond = e.BytesPerSecond;
        job.EtaSeconds = e.EtaSeconds;
        job.Ratio = e.Ratio;
        if (!string.IsNullOrWhiteSpace(e.PowerSummary))
        {
            job.PowerSummary = e.PowerSummary;
        }
    }

    private void ApplyResult(JobItem job, WorkerEvent e)
    {
        if (e.Cancelled)
        {
            FinalizeCore(job, ok: false, cancelled: true, "Cancelled — no partial files were kept");
            return;
        }

        job.Entries = e.Entries;
        job.Skipped = e.Skipped;
        job.InputBytes = e.InputBytes;
        job.OutputBytes = e.OutputBytes;
        job.ElapsedMs = e.ElapsedMs;
        job.Ratio = e.Ratio;
        if (!string.IsNullOrWhiteSpace(e.OutputPath)) job.OutputPath = e.OutputPath;
        else if (!job.HasOutput && job.Kind == JobKind.Extract) job.OutputPath = job.Request.OutputPath;
        else if (!job.HasOutput && job.Kind == JobKind.Create) job.OutputPath = job.Request.OutputPath;
        if (!string.IsNullOrWhiteSpace(e.PowerSummary)) job.PowerSummary = e.PowerSummary;

        if (e.Success == true)
        {
            job.Percent = 100;
            FinalizeCore(job, ok: true, cancelled: false, e.Message ?? "Completed");
        }
        else
        {
            FinalizeCore(job, ok: false, cancelled: false, e.Message ?? "The job failed.");
        }
    }

    private void FinalizeOnUi(JobItem job, bool ok, bool cancelled, string message)
    {
        OnUi(() => FinalizeCore(job, ok, cancelled, message));
    }

    private void FinalizeCore(JobItem job, bool ok, bool cancelled, string message)
    {
        if (job.Finalized)
        {
            return;
        }

        job.Finalized = true;
        job.Message = message;
        job.FinishedAt = DateTime.Now;
        job.Status = cancelled ? JobStatus.Cancelled : ok ? JobStatus.Completed : JobStatus.Failed;
        job.Phase = job.StatusLabel;
        if (ok)
        {
            job.CurrentFile = string.Empty;
            if (job.ElapsedMs <= 0 && job.StartedAt is { } started)
            {
                job.ElapsedMs = (long)(DateTime.Now - started).TotalMilliseconds;
            }
            if (job.OutputPath is not null)
            {
                try
                {
                    if (job.Kind == JobKind.Create && File.Exists(job.OutputPath))
                    {
                        job.OutputBytes = new FileInfo(job.OutputPath).Length;
                    }
                }
                catch
                {
                    // Sizing is informational only.
                }
            }
        }
        RaiseAllComputed(job);
        StateChanged?.Invoke();
        JobFinished?.Invoke(job);
    }

    private static void RaiseAllComputed(JobItem job)
    {
        foreach (var name in new[]
                 {
                     nameof(JobItem.StatusLabel), nameof(JobItem.StatusDetail), nameof(JobItem.PercentText),
                     nameof(JobItem.SpeedText), nameof(JobItem.EtaText), nameof(JobItem.ElapsedText),
                     nameof(JobItem.ProgressSummary), nameof(JobItem.IsActive), nameof(JobItem.CanPause),
                     nameof(JobItem.CanResume), nameof(JobItem.CanCancel), nameof(JobItem.CanRemove),
                     nameof(JobItem.IsFinished), nameof(JobItem.IsFailed), nameof(JobItem.IsCompleted)
                 })
        {
            job.RaisePublic(name);
        }
    }

    private static void SendCommand(JobItem job, string command)
    {
        try
        {
            if (job.Process is { HasExited: false } process)
            {
                process.StandardInput.WriteLine(command);
                process.StandardInput.Flush();
            }
        }
        catch
        {
            // The process may have just exited.
        }
    }

    private void OnUi(Action action)
    {
        if (_dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            _dispatcher.BeginInvoke(action);
        }
    }

    private T OnUiSync<T>(Func<T> func) =>
        _dispatcher.CheckAccess() ? func() : _dispatcher.Invoke(func);

    public void Shutdown()
    {
        foreach (var job in Jobs.Where(j => j.IsActive).ToList())
        {
            Cancel(job);
        }
    }
}

public static class WorkerLocator
{
    public static string? Resolve()
    {
        var baseDirectory = AppContext.BaseDirectory;
        var candidates = new List<string>
        {
            Path.Combine(baseDirectory, "worker", "NullZip.Worker.exe"),
            Path.Combine(baseDirectory, "NullZip.Worker.exe")
        };

        // Development fallback: walk up to the repository root and find the worker build.
        var directory = new DirectoryInfo(baseDirectory);
        for (var i = 0; i < 8 && directory is not null; i++, directory = directory.Parent)
        {
            if (!File.Exists(Path.Combine(directory.FullName, "NullZip.slnx")) && !File.Exists(Path.Combine(directory.FullName, "NullZip.sln")))
            {
                continue;
            }

            foreach (var configuration in new[] { "Debug", "Release" })
            {
                candidates.Add(Path.Combine(directory.FullName, "src", "NullZip.Worker", "bin", configuration, "net10.0", "NullZip.Worker.exe"));
                candidates.Add(Path.Combine(directory.FullName, "src", "NullZip.Worker", "bin", configuration, "net10.0", "win-x64", "NullZip.Worker.exe"));
            }
        }

        return candidates.FirstOrDefault(File.Exists);
    }
}
