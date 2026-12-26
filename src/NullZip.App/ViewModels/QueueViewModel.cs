using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using NullZip.App.Infrastructure;
using NullZip.App.Services;
using NullZip.App.Views;
using NullZip.Core.Worker;

namespace NullZip.App.ViewModels;

public sealed class QueueViewModel : ObservableObject
{
    private readonly MainViewModel _main;

    public QueueViewModel(MainViewModel main)
    {
        _main = main;
        PauseCommand = new RelayCommand(p => { if (p is JobItem job) AppServices.Jobs.Pause(job); }, p => p is JobItem { CanPause: true });
        ResumeCommand = new RelayCommand(p => { if (p is JobItem job) AppServices.Jobs.Resume(job); }, p => p is JobItem { CanResume: true });
        CancelCommand = new RelayCommand(p => { if (p is JobItem job) AppServices.Jobs.Cancel(job); }, p => p is JobItem { CanCancel: true });
        RemoveCommand = new RelayCommand(p => { if (p is JobItem job) AppServices.Jobs.Remove(job); }, p => p is JobItem { CanRemove: true });
        ClearFinishedCommand = new RelayCommand(() => AppServices.Jobs.ClearFinished(), () => Jobs.Any(j => j.IsFinished));
        RetryCommand = new RelayCommand(p => { if (p is JobItem job) Retry(job); }, p => p is JobItem { IsFinished: true });
        OpenCreateCommand = new RelayCommand(() => _main.Navigate(NavPage.Create));
        OpenBrowseCommand = new RelayCommand(() => _main.Navigate(NavPage.Browse));
        OpenOutputCommand = new RelayCommand(p =>
        {
            if (p is JobItem { OutputPath: { } path })
            {
                DialogHelpers.OpenInExplorer(path);
            }
        });

        AppServices.Jobs.StateChanged += Refresh;
        AppServices.Jobs.JobFinished += _ => Refresh();
        AppServices.Jobs.Jobs.CollectionChanged += (_, _) => Refresh();
        Refresh();
    }

    public ObservableCollection<JobItem> Jobs => AppServices.Jobs.Jobs;

    public bool HasJobs => Jobs.Count > 0;
    public bool IsEmpty => Jobs.Count == 0;
    public bool HasFinished => Jobs.Any(j => j.IsFinished);
    public int ActiveCount => Jobs.Count(j => j.IsActive);
    public int QueuedCount => Jobs.Count(j => j.IsQueued);
    public string SummaryText
    {
        get
        {
            if (Jobs.Count == 0)
            {
                return "No jobs yet";
            }
            var running = ActiveCount;
            var queued = QueuedCount;
            var finished = Jobs.Count - running - queued;
            var parts = new List<string>();
            if (running > 0) parts.Add($"{running} running");
            if (queued > 0) parts.Add($"{queued} queued");
            if (finished > 0) parts.Add($"{finished} finished");
            return string.Join(" · ", parts);
        }
    }

    public string ProcessingNote => "Jobs run one at a time so each one gets its full Power Draw budget.";

    public ICommand PauseCommand { get; }
    public ICommand ResumeCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand RemoveCommand { get; }
    public ICommand ClearFinishedCommand { get; }
    public ICommand RetryCommand { get; }
    public ICommand OpenCreateCommand { get; }
    public ICommand OpenBrowseCommand { get; }
    public ICommand OpenOutputCommand { get; }

    public void Refresh()
    {
        Raise(nameof(HasJobs));
        Raise(nameof(IsEmpty));
        Raise(nameof(HasFinished));
        Raise(nameof(ActiveCount));
        Raise(nameof(QueuedCount));
        Raise(nameof(SummaryText));
        (ClearFinishedCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (PauseCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ResumeCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (CancelCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (RemoveCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (RetryCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (OpenOutputCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    private void Retry(JobItem job)
    {
        var source = job.Request;
        var title = job.Title;
        var detail = job.Kind switch
        {
            JobKind.Create => $"{source.Sources.Count} {(source.Sources.Count == 1 ? "source" : "sources")} · {source.FormatId.ToUpperInvariant()} · level {source.CompressionLevel}",
            JobKind.Extract => $"{(source.SelectedEntries is { Count: > 0 } ? "Selected entries" : "All entries")}  →  {source.OutputPath}",
            _ => $"Verify integrity · {Path.GetFileName(source.InputPath ?? "archive")}"
        };

        var password = source.Password;
        if (source.Operation is WorkerOperation.Extract or WorkerOperation.Test &&
            job.Status == JobStatus.Failed &&
            NullZip.Core.Engine.ArchiveErrorFormatter.IsPasswordRelated(new InvalidOperationException(job.Message ?? string.Empty)))
        {
            var entered = PasswordDialog.Prompt(
                System.Windows.Application.Current?.MainWindow,
                Path.GetFileName(source.InputPath ?? "archive"),
                retry: !string.IsNullOrEmpty(password));
            if (string.IsNullOrEmpty(entered))
            {
                return;
            }
            password = entered;
        }

        var mode = PowerDrawDialog.Prompt(
            System.Windows.Application.Current?.MainWindow,
            title,
            "Retry · " + detail,
            job.Kind,
            AppServices.Settings);
        if (mode is null)
        {
            return;
        }

        var copy = new WorkerRequest
        {
            Operation = source.Operation,
            InputPath = source.InputPath,
            OutputPath = source.OutputPath,
            Sources = [.. source.Sources],
            FormatId = source.FormatId,
            CompressionLevel = source.CompressionLevel,
            Password = password,
            EncryptHeaders = source.EncryptHeaders,
            Solid = source.Solid,
            VolumeSizeBytes = source.VolumeSizeBytes,
            CreateSfx = source.CreateSfx,
            SfxStubPath = source.SfxStubPath,
            PowerMode = mode.Value.ToString(),
            Overwrite = source.Overwrite,
            PreserveFileTime = source.PreserveFileTime,
            SelectedEntries = source.SelectedEntries is null ? null : [.. source.SelectedEntries],
            BufferSizeKb = source.BufferSizeKb
        };

        AppServices.Jobs.Enqueue(copy, title, job.Subtitle, mode.Value);
        _main.ShowToast("Job re-queued", $"{title} · {mode.Value}", "IconRefresh");
    }
}
