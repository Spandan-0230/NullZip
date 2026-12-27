using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using NullZip.App.Infrastructure;
using NullZip.App.Services;
using NullZip.Core.Engine;
using NullZip.Core.Models;
using NullZip.Core.Power;

namespace NullZip.App.ViewModels;

public sealed class BenchmarkFormatOption : ObservableObject
{
    private readonly Action _changed;
    private bool _isSelected;

    public BenchmarkFormatOption(ArchiveFormatOption format, bool isSelected, Action changed)
    {
        Format = format;
        _isSelected = isSelected;
        _changed = changed;
    }

    public ArchiveFormatOption Format { get; }
    public string Id => Format.Id;
    public string Name => Format.Name;
    public string Description => Format.Description;
    public string Extension => Format.Extension;
    public string AutomationName => $"Benchmark {Format.Name}";

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (Set(ref _isSelected, value))
            {
                _changed();
            }
        }
    }
}

public sealed class BenchmarkSizeOption
{
    public required string Label { get; init; }
    public int Bytes { get; init; }
    public override string ToString() => Label;
}

public sealed class BenchmarkResultItem
{
    public BenchmarkResultItem(BenchmarkResult result)
    {
        Result = result;
    }

    public BenchmarkResult Result { get; }
    public string FormatName => Result.FormatName;
    public string FormatId => Result.FormatId;
    public string LevelText => $"Level {Result.Level}";
    public string RatioText => $"{Result.Ratio * 100:0.0}%";
    public string OutputSizeText => PowerPlan.FormatBytes(Result.OutputBytes);
    public string InputSizeText => PowerPlan.FormatBytes(Result.InputBytes);
    public string EncodeSpeedText => $"{Result.EncodeMegabytesPerSecond:0.0} MB/s";
    public string DecodeSpeedText => $"{Result.DecodeMegabytesPerSecond:0.0} MB/s";
    public string EncodeTimeText => FormatTime(Result.EncodeMilliseconds);
    public string DecodeTimeText => FormatTime(Result.DecodeMilliseconds);
    public string SavedText => Result.Ratio <= 1
        ? $"{Result.SpaceSavedPercent:0.0}% smaller"
        : $"{-Result.SpaceSavedPercent:0.0}% larger";
    public string VerifiedLabel => Result.Verified ? "Verified" : "Unchecked";
    public Geometry? Icon => Application.Current?.TryFindResource("IconBolt") as Geometry;

    private static string FormatTime(double milliseconds)
    {
        if (milliseconds < 1000)
        {
            return $"{Math.Max(1, (int)Math.Round(milliseconds))} ms";
        }
        return $"{milliseconds / 1000:0.00} s";
    }
}

public sealed class BenchmarkViewModel : ObservableObject
{
    private static readonly string[] LevelNames =
    [
        "Store", "Fastest", "Very fast", "Fast", "Quick", "Balanced", "Good", "Strong", "Very strong", "Maximum"
    ];

    private static readonly string[] DefaultFormatIds = ["7z", "zip", "tar.zst", "zst"];

    public static IReadOnlyList<BenchmarkSizeOption> SizeOptions { get; } =
    [
        new() { Label = "1 MB", Bytes = 1 * 1024 * 1024 },
        new() { Label = "4 MB", Bytes = 4 * 1024 * 1024 },
        new() { Label = "8 MB", Bytes = 8 * 1024 * 1024 }
    ];

    private readonly MainViewModel _main;
    private CancellationTokenSource? _cts;
    private int _runId;
    private bool _suppressFormatChecks;

    private BenchmarkSizeOption _selectedSizeOption = SizeOptions[1];
    private int _compressionLevel;
    private bool _isRunning;
    private double _percent;
    private string _progressTitle = string.Empty;
    private string _progressDetail = string.Empty;
    private string _statusText = string.Empty;
    private string _formatSummary = string.Empty;
    private string _resultsSubtitle = "No results yet";
    private int _runCaseCount;

    public BenchmarkViewModel(MainViewModel main)
    {
        _main = main;
        _compressionLevel = Math.Clamp(AppServices.Settings.DefaultCompressionLevel, 1, 9);

        foreach (var format in ArchiveFormatCatalog.Creatable)
        {
            var selected = DefaultFormatIds.Contains(format.Id, StringComparer.OrdinalIgnoreCase);
            Formats.Add(new BenchmarkFormatOption(format, selected, OnFormatChanged));
        }

        RunCommand = new AsyncRelayCommand(RunAsync, () => CanRun);
        CancelCommand = new RelayCommand(Cancel, () => IsRunning);
        SelectAllFormatsCommand = new RelayCommand(SelectAllFormats, () => IsIdle && SelectedFormatCount < Formats.Count);
        ResetFormatsCommand = new RelayCommand(ResetFormats, () => IsIdle && !IsDefaultSelection());
        ClearResultsCommand = new RelayCommand(ClearResults, () => HasResults && IsIdle);

        UpdateFormatSummary();
    }

    public ObservableCollection<BenchmarkFormatOption> Formats { get; } = [];
    public ObservableCollection<BenchmarkResultItem> Results { get; } = [];
    public IReadOnlyList<BenchmarkSizeOption> Sizes => SizeOptions;

    // ----- Options -----
    public BenchmarkSizeOption SelectedSizeOption
    {
        get => _selectedSizeOption;
        set
        {
            if (value is not null && Set(ref _selectedSizeOption, value))
            {
                Raise(nameof(OptionsSummary));
            }
        }
    }

    public int CompressionLevel
    {
        get => _compressionLevel;
        set
        {
            var clamped = Math.Clamp(value, 1, 9);
            if (Set(ref _compressionLevel, clamped))
            {
                Raise(nameof(LevelName));
                Raise(nameof(LevelSummary));
                Raise(nameof(LevelDescription));
                Raise(nameof(OptionsSummary));
            }
        }
    }

    public string LevelName => LevelNames[Math.Clamp(CompressionLevel, 0, 9)];
    public string LevelSummary => $"Level {CompressionLevel} of 9 \u00B7 {LevelName}";
    public string OptionsSummary => $"{SelectedSizeOption.Label} synthetic payload \u00B7 level {CompressionLevel}";
    public string LevelDescription =>
        "Levels 1-9 map to each codec's own effort scale. TAR is uncompressed, and BZip2 and LZip pick their block size automatically, so the level has little or no effect on those three.";

    public int SelectedFormatCount => Formats.Count(f => f.IsSelected);
    public bool HasNoFormatSelected => SelectedFormatCount == 0;
    public string FormatSummary
    {
        get => _formatSummary;
        private set => Set(ref _formatSummary, value);
    }

    // ----- Run state -----
    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (Set(ref _isRunning, value))
            {
                Raise(nameof(IsIdle));
                Raise(nameof(CanRun));
                Raise(nameof(RunTitle));
                Raise(nameof(RunLabel));
                Raise(nameof(ShowEmptyState));
                Raise(nameof(ShowRunHint));
                RaiseResultState();
                RaiseCommands();
            }
        }
    }

    public bool IsIdle => !IsRunning;
    public bool CanRun => !IsRunning && SelectedFormatCount > 0;
    public string RunTitle => SelectedFormatCount == 0
        ? "Choose at least one format"
        : "Ready to measure";
    public string RunLabel => IsRunning ? "Benchmarking..." : "Run benchmark";
    public string RunHint => "Runs in-process on synthetic data. No Power Draw prompt, no network, and no changes to your files.";
    public bool ShowRunHint => IsIdle && !HasStatus;
    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (Set(ref _statusText, value))
            {
                Raise(nameof(HasStatus));
                Raise(nameof(ShowRunHint));
            }
        }
    }

    public bool HasStatus => !string.IsNullOrEmpty(StatusText);

    public double Percent
    {
        get => _percent;
        private set
        {
            var clamped = Math.Clamp(value, 0, 100);
            if (Set(ref _percent, clamped))
            {
                Raise(nameof(PercentText));
            }
        }
    }

    public string PercentText => $"{Percent:0}%";
    public string ProgressTitle { get => _progressTitle; private set => Set(ref _progressTitle, value); }
    public string ProgressDetail { get => _progressDetail; private set => Set(ref _progressDetail, value); }

    // ----- Results -----
    public bool HasResults => Results.Count > 0;
    public bool ShowEmptyState => IsIdle && Results.Count == 0;
    public bool ShowWaitingState => IsRunning && Results.Count == 0;
    public bool HasBestStats => Results.Count > 0;
    public string ResultsSubtitle
    {
        get => _resultsSubtitle;
        private set => Set(ref _resultsSubtitle, value);
    }

    public string BestCompressionText
    {
        get
        {
            if (Results.Count == 0)
            {
                return string.Empty;
            }
            var best = Results.OrderBy(r => r.Result.Ratio).First();
            return $"{best.FormatName} \u00B7 {best.RatioText}";
        }
    }

    public string FastestEncodeText
    {
        get
        {
            if (Results.Count == 0)
            {
                return string.Empty;
            }
            var fastest = Results.OrderByDescending(r => r.Result.EncodeMegabytesPerSecond).First();
            return $"{fastest.FormatName} \u00B7 {fastest.EncodeSpeedText}";
        }
    }

    // ----- Commands -----
    public ICommand RunCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand SelectAllFormatsCommand { get; }
    public ICommand ResetFormatsCommand { get; }
    public ICommand ClearResultsCommand { get; }

    private void OnFormatChanged()
    {
        if (_suppressFormatChecks)
        {
            return;
        }

        UpdateFormatSummary();
        Raise(nameof(SelectedFormatCount));
        Raise(nameof(HasNoFormatSelected));
        Raise(nameof(CanRun));
        Raise(nameof(RunTitle));
        Raise(nameof(OptionsSummary));
        RaiseCommands();
    }

    private void UpdateFormatSummary()
    {
        FormatSummary = $"{SelectedFormatCount} of {Formats.Count} selected";
    }

    private bool IsDefaultSelection() =>
        Formats.All(f => f.IsSelected == DefaultFormatIds.Contains(f.Id, StringComparer.OrdinalIgnoreCase));

    private void SelectAllFormats()
    {
        SetFormats(_ => true);
    }

    private void ResetFormats()
    {
        SetFormats(f => DefaultFormatIds.Contains(f.Id, StringComparer.OrdinalIgnoreCase));
    }

    private void SetFormats(Func<BenchmarkFormatOption, bool> selector)
    {
        _suppressFormatChecks = true;
        try
        {
            foreach (var format in Formats)
            {
                format.IsSelected = selector(format);
            }
        }
        finally
        {
            _suppressFormatChecks = false;
        }

        UpdateFormatSummary();
        Raise(nameof(SelectedFormatCount));
        Raise(nameof(HasNoFormatSelected));
        Raise(nameof(CanRun));
        Raise(nameof(RunTitle));
        RaiseCommands();
    }

    private async Task RunAsync()
    {
        if (IsRunning || SelectedFormatCount == 0)
        {
            return;
        }

        var formatOptions = Formats.Where(f => f.IsSelected).ToList();
        var requests = formatOptions.Select(f => new BenchmarkRequest(f.Id, CompressionLevel)).ToList();
        var size = SelectedSizeOption.Bytes;
        var runId = ++_runId;
        using var cts = new CancellationTokenSource();
        _cts = cts;

        Results.Clear();
        StatusText = string.Empty;
        Percent = 0;
        _runCaseCount = requests.Count;
        ProgressTitle = $"Preparing {PowerPlan.FormatBytes(size)} synthetic payload...";
        ProgressDetail = $"{requests.Count} {(requests.Count == 1 ? "case" : "cases")} \u00B7 level {CompressionLevel}";
        IsRunning = true;
        RaiseResultState();

        var progress = new Progress<BenchmarkProgress>(update => OnBenchmarkProgress(runId, update));
        var stopwatch = Stopwatch.StartNew();
        var finished = false;
        try
        {
            var results = await BenchmarkRunner.RunAsync(requests, size, progress, cts.Token);
            stopwatch.Stop();
            finished = true;
            Percent = 100;
            StatusText = $"Finished in {FormatElapsed(stopwatch.Elapsed)} \u00B7 {results.Count} {(results.Count == 1 ? "case" : "cases")} verified";
            _main.ShowToast(
                "Benchmark complete",
                $"{results.Count} {(results.Count == 1 ? "format" : "formats")} \u00B7 {PowerPlan.FormatBytes(size)} in {FormatElapsed(stopwatch.Elapsed)}",
                "IconCheck");
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            StatusText = $"Cancelled after {Results.Count} of {requests.Count} {(requests.Count == 1 ? "case" : "cases")}";
            _main.ShowToast("Benchmark cancelled", $"{Results.Count} of {requests.Count} cases finished", "IconInfo");
        }
        finally
        {
            if (runId == _runId)
            {
                _cts = null;
                IsRunning = false;
                if (finished)
                {
                    Percent = 100;
                }
                RaiseResultState();
                RaiseCommands();
            }
        }
    }

    private void OnBenchmarkProgress(int runId, BenchmarkProgress update)
    {
        if (runId != _runId)
        {
            return;
        }

        Percent = update.OverallPercent;
        ProgressTitle = $"{update.FormatName} \u00B7 level {update.Level}";
        ProgressDetail = update.Phase switch
        {
            "Encoding" => $"Case {update.CaseIndex + 1} of {update.CaseCount} \u00B7 encoding",
            "Decoding" => $"Case {update.CaseIndex + 1} of {update.CaseCount} \u00B7 decoding and verifying",
            "Done" => $"Case {update.CaseIndex + 1} of {update.CaseCount} \u00B7 verified",
            _ => $"Case {update.CaseIndex + 1} of {update.CaseCount}"
        };

        if (update.Phase == "Done" && update.Result is not null)
        {
            Results.Add(new BenchmarkResultItem(update.Result));
            RaiseResultState();
        }
    }

    private void Cancel()
    {
        _cts?.Cancel();
    }

    private void ClearResults()
    {
        if (IsRunning)
        {
            return;
        }

        _runId++;
        Results.Clear();
        StatusText = string.Empty;
        Percent = 0;
        ProgressTitle = string.Empty;
        ProgressDetail = string.Empty;
        RaiseResultState();
    }

    private void RaiseResultState()
    {
        Raise(nameof(HasResults));
        Raise(nameof(ShowEmptyState));
        Raise(nameof(ShowWaitingState));
        Raise(nameof(HasBestStats));
        Raise(nameof(BestCompressionText));
        Raise(nameof(FastestEncodeText));
        UpdateResultsSubtitle();
        RaiseCommands();
    }

    private void UpdateResultsSubtitle()
    {
        if (IsRunning)
        {
            ResultsSubtitle = Results.Count == 0
                ? $"Running {_runCaseCount} {(_runCaseCount == 1 ? "case" : "cases")}..."
                : $"{Results.Count} of {_runCaseCount} cases done";
            return;
        }

        if (Results.Count == 0)
        {
            ResultsSubtitle = "No results yet";
            return;
        }

        ResultsSubtitle = $"{Results.Count} {(Results.Count == 1 ? "case" : "cases")} \u00B7 {PowerPlan.FormatBytes(Results[0].Result.InputBytes)} payload each";
    }

    private void RaiseCommands()
    {
        (RunCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (CancelCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (SelectAllFormatsCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ResetFormatsCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ClearResultsCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    private static string FormatElapsed(TimeSpan duration)
    {
        if (duration.TotalSeconds < 1)
        {
            return $"{Math.Max(1, (int)Math.Round(duration.TotalMilliseconds))} ms";
        }
        if (duration.TotalSeconds < 60)
        {
            return $"{duration.TotalSeconds:0.00} s";
        }
        return $"{(int)duration.TotalMinutes}m {duration.Seconds}s";
    }
}
