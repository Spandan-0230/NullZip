using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using NullZip.App.Infrastructure;
using NullZip.App.Services;
using NullZip.Core.Hashing;
using NullZip.Core.Power;

namespace NullZip.App.ViewModels;

public sealed class ChecksumAlgorithmOption : ObservableObject
{
    private readonly Action _changed;
    private bool _isSelected;

    public ChecksumAlgorithmOption(ChecksumDefinition definition, bool isSelected, Action changed)
    {
        Definition = definition;
        _isSelected = isSelected;
        _changed = changed;
    }

    public ChecksumDefinition Definition { get; }
    public string Name => Definition.Name;
    public string Description => Definition.Description;
    public string AutomationName => $"{Definition.Name} checksum, {Definition.BitLength}-bit";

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

public sealed class ChecksumFileItem
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    public required string Folder { get; init; }
    public long Size { get; init; }
    public string SizeText => PowerPlan.FormatBytes(Size);
    public Geometry? Icon => Application.Current?.TryFindResource("IconFile") as Geometry;
    public string RemoveLabel => $"Remove {Name}";
}

public sealed class ChecksumResultRow : ObservableObject
{
    private bool _isMatch;
    private bool _isMismatch;

    public ChecksumResultRow(ChecksumDigest digest)
    {
        Digest = digest;
    }

    public ChecksumDigest Digest { get; }
    public string Name => Digest.Name;
    public string Hex => Digest.Hex;
    public string CopyLabel => $"Copy {Name} hash";

    public bool IsMatch
    {
        get => _isMatch;
        private set
        {
            if (Set(ref _isMatch, value))
            {
                Raise(nameof(MatchLabel));
            }
        }
    }

    public bool IsMismatch
    {
        get => _isMismatch;
        private set
        {
            if (Set(ref _isMismatch, value))
            {
                Raise(nameof(MatchLabel));
            }
        }
    }

    public string MatchLabel => IsMatch ? "Match" : IsMismatch ? "Mismatch" : string.Empty;

    /// <summary>
    /// Marks the row only when the expected value has the same length as this digest, so pasting
    /// a SHA-256 value doesn't flag unrelated CRC-32 or SHA-512 rows.
    /// </summary>
    public void UpdateExpected(string normalizedExpected, bool wellFormed)
    {
        var compatible = wellFormed && normalizedExpected.Length == Hex.Length;
        IsMatch = compatible && string.Equals(normalizedExpected, Hex, StringComparison.Ordinal);
        IsMismatch = compatible && !IsMatch;
    }
}

public sealed class ChecksumResultItem : ObservableObject
{
    private int _matchCount;
    private bool _hasCompatibleRow;

    public ChecksumResultItem(ChecksumFileItem file, IReadOnlyList<ChecksumDigest> digests, TimeSpan duration, string? errorMessage = null)
    {
        File = file;
        FileName = file.Name;
        FilePath = file.Path;
        Folder = file.Folder;
        SizeText = file.SizeText;
        DurationText = FormatDuration(duration);
        ErrorMessage = errorMessage;
        Rows = new ObservableCollection<ChecksumResultRow>(digests.Select(d => new ChecksumResultRow(d)));
    }

    public ChecksumFileItem File { get; }
    public string FileName { get; }
    public string FilePath { get; }
    public string Folder { get; }
    public string SizeText { get; }
    public string DurationText { get; }
    public ObservableCollection<ChecksumResultRow> Rows { get; }
    public string? ErrorMessage { get; }
    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);
    public bool HasRows => !HasError && Rows.Count > 0;
    public bool HasMatch => _matchCount > 0;
    public bool ShowNoMatch => _hasCompatibleRow && _matchCount == 0;
    public bool ShowMatchSummary => HasMatch || ShowNoMatch;
    public string MatchSummaryLabel => HasMatch ? "Verified" : "No match";
    public Geometry? Icon => Application.Current?.TryFindResource("IconFile") as Geometry;
    public string CopyAllLabel => $"Copy all hashes for {FileName}";

    public void UpdateExpected(string normalizedExpected, bool wellFormed)
    {
        var matches = 0;
        var compatible = false;
        foreach (var row in Rows)
        {
            row.UpdateExpected(normalizedExpected, wellFormed);
            if (row.IsMatch)
            {
                matches++;
                compatible = true;
            }
            else if (row.IsMismatch)
            {
                compatible = true;
            }
        }

        _matchCount = matches;
        _hasCompatibleRow = compatible;
        Raise(nameof(HasMatch));
        Raise(nameof(ShowNoMatch));
        Raise(nameof(ShowMatchSummary));
        Raise(nameof(MatchSummaryLabel));
    }

    public string BuildClipboardText() =>
        FileName + Environment.NewLine + string.Join(Environment.NewLine, Rows.Select(r => $"{r.Name}: {r.Hex}"));

    private static string FormatDuration(TimeSpan duration)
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

public sealed class ToolsViewModel : ObservableObject
{
    public const int MaxFiles = 2000;

    private readonly MainViewModel _main;
    private readonly HashSet<string> _pathSet = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _cts;
    private int _runId;
    private bool _suppressAlgorithmSave;

    private bool _isRunning;
    private double _percent;
    private string _progressFile = string.Empty;
    private string _progressDetail = string.Empty;
    private string _statusText = string.Empty;
    private string _notice = string.Empty;
    private string _expectedHash = string.Empty;
    private string _fileSummary = "No files yet";
    private string _algorithmSummary = string.Empty;
    private string _resultsSubtitle = "No checksums yet";

    private long _runTotalBytes;
    private long _runCompletedBytes;
    private long _runCurrentFileSize;
    private int _runFileCount;
    private int _runFileIndex;

    private bool _showExpectedBanner;
    private bool _expectedBannerMatched;
    private string _expectedBannerTitle = string.Empty;
    private string _expectedBannerDetail = string.Empty;

    public ToolsViewModel(MainViewModel main)
    {
        _main = main;

        var saved = new HashSet<string>(AppServices.Settings.ChecksumAlgorithms ?? [], StringComparer.OrdinalIgnoreCase);
        var useSaved = ChecksumCatalog.All.Any(d => saved.Contains(d.Id));
        foreach (var definition in ChecksumCatalog.All)
        {
            var selected = useSaved
                ? saved.Contains(definition.Id)
                : ChecksumCatalog.DefaultSelection.Contains(definition.Algorithm);
            Algorithms.Add(new ChecksumAlgorithmOption(definition, selected, OnAlgorithmChanged));
        }
        if (!Algorithms.Any(a => a.IsSelected))
        {
            ApplyDefaultSelection();
        }

        AddFilesCommand = new RelayCommand(AddFiles, () => IsIdle);
        AddFolderCommand = new RelayCommand(AddFolder, () => IsIdle);
        RemoveFileCommand = new RelayCommand(p => { if (p is ChecksumFileItem item) RemoveFile(item); }, _ => IsIdle);
        ClearFilesCommand = new RelayCommand(ClearFiles, () => IsIdle && HasFiles);
        SelectAllAlgorithmsCommand = new RelayCommand(SelectAllAlgorithms, () => IsIdle && SelectedAlgorithmCount < Algorithms.Count);
        ResetAlgorithmsCommand = new RelayCommand(ResetAlgorithms, () => IsIdle && !IsDefaultSelection());
        ClearExpectedCommand = new RelayCommand(() => ExpectedHash = string.Empty, () => HasExpectedInput && IsIdle);
        ComputeCommand = new AsyncRelayCommand(ComputeAsync, () => CanCompute);
        CancelCommand = new RelayCommand(Cancel, () => IsRunning);
        ClearResultsCommand = new RelayCommand(ClearResults, () => HasResults && IsIdle);
        CopyHashCommand = new RelayCommand(p => { if (p is ChecksumResultRow row) CopyHash(row); });
        CopyAllCommand = new RelayCommand(p => { if (p is ChecksumResultItem item) CopyAll(item); });

        UpdateAlgorithmSummary();
        UpdateFileSummary();
    }

    public ObservableCollection<ChecksumAlgorithmOption> Algorithms { get; } = [];
    public ObservableCollection<ChecksumFileItem> Files { get; } = [];
    public ObservableCollection<ChecksumResultItem> Results { get; } = [];

    // ----- Files -----
    public bool HasFiles => Files.Count > 0;
    public string FileSummary { get => _fileSummary; private set => Set(ref _fileSummary, value); }
    public string Notice { get => _notice; private set { if (Set(ref _notice, value)) Raise(nameof(HasNotice)); } }
    public bool HasNotice => !string.IsNullOrEmpty(Notice);

    // ----- Algorithms -----
    public int SelectedAlgorithmCount => Algorithms.Count(a => a.IsSelected);
    public bool HasNoAlgorithmSelected => SelectedAlgorithmCount == 0;
    public string AlgorithmSummary { get => _algorithmSummary; private set => Set(ref _algorithmSummary, value); }

    // ----- Run state -----
    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (Set(ref _isRunning, value))
            {
                Raise(nameof(IsIdle));
                Raise(nameof(ShowEmptyState));
                Raise(nameof(ShowWaitingState));
                Raise(nameof(ComputeLabel));
                Raise(nameof(ResultsSubtitle));
                Raise(nameof(CanCompute));
                Raise(nameof(ShowRunHint));
                Raise(nameof(RunTitle));
                RaiseCommands();
            }
        }
    }

    public bool IsIdle => !IsRunning;
    public bool CanCompute => HasFiles && SelectedAlgorithmCount > 0 && !IsRunning;
    public bool ShowRunHint => IsIdle && !HasStatus;
    public string RunTitle => !HasFiles
        ? "Add files to begin"
        : SelectedAlgorithmCount == 0
            ? "Choose an algorithm"
            : "Ready when you are";
    public string ComputeLabel => IsRunning ? "Computing…" : "Compute checksums";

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
    public string ProgressFile { get => _progressFile; private set => Set(ref _progressFile, value); }
    public string ProgressDetail { get => _progressDetail; private set => Set(ref _progressDetail, value); }

    // ----- Results -----
    public bool HasResults => Results.Count > 0;
    public bool ShowEmptyState => !IsRunning && Results.Count == 0;
    public bool ShowWaitingState => IsRunning && Results.Count == 0;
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

    public string ResultsSubtitle
    {
        get => _resultsSubtitle;
        private set => Set(ref _resultsSubtitle, value);
    }

    // ----- Expected hash comparison -----
    public string ExpectedHash
    {
        get => _expectedHash;
        set
        {
            if (Set(ref _expectedHash, value ?? string.Empty))
            {
                Raise(nameof(HasExpectedInput));
                Raise(nameof(ExpectedHint));
                RefreshExpectedMatches();
                RaiseCommands();
            }
        }
    }

    public bool HasExpectedInput => !string.IsNullOrWhiteSpace(ExpectedHash);

    public string ExpectedHint
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_expectedHash))
            {
                return "Optional. Paste a hash and matching results are marked as they finish.";
            }
            if (!ChecksumMatcher.IsWellFormed(_expectedHash))
            {
                return "Hashes only contain hex characters (0–9, a–f), spaces, dashes, or colons.";
            }
            return $"Comparing {ChecksumMatcher.Normalize(_expectedHash).Length}-character hashes against your results.";
        }
    }

    public bool ShowExpectedBanner { get => _showExpectedBanner; private set => Set(ref _showExpectedBanner, value); }
    public bool ExpectedBannerMatched
    {
        get => _expectedBannerMatched;
        private set
        {
            if (Set(ref _expectedBannerMatched, value))
            {
                Raise(nameof(ExpectedBannerGlyph));
            }
        }
    }
    public string ExpectedBannerTitle { get => _expectedBannerTitle; private set => Set(ref _expectedBannerTitle, value); }
    public string ExpectedBannerDetail { get => _expectedBannerDetail; private set => Set(ref _expectedBannerDetail, value); }
    public Geometry? ExpectedBannerGlyph => Application.Current?.TryFindResource(ExpectedBannerMatched ? "IconCheck" : "IconInfo") as Geometry;

    // ----- Commands -----
    public ICommand AddFilesCommand { get; }
    public ICommand AddFolderCommand { get; }
    public ICommand RemoveFileCommand { get; }
    public ICommand ClearFilesCommand { get; }
    public ICommand SelectAllAlgorithmsCommand { get; }
    public ICommand ResetAlgorithmsCommand { get; }
    public ICommand ClearExpectedCommand { get; }
    public ICommand ComputeCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand ClearResultsCommand { get; }
    public ICommand CopyHashCommand { get; }
    public ICommand CopyAllCommand { get; }

    // ----- File management -----

    public void AddDroppedPaths(IEnumerable<string> paths) => AddPaths(paths);

    public void AddPaths(IEnumerable<string> paths)
    {
        if (IsRunning)
        {
            return;
        }

        var added = 0;
        var unreadable = 0;
        var truncated = false;

        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(raw);
            }
            catch
            {
                unreadable++;
                continue;
            }

            if (Directory.Exists(fullPath))
            {
                try
                {
                    var options = new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = true,
                        AttributesToSkip = FileAttributes.ReparsePoint,
                        ReturnSpecialDirectories = false
                    };
                    var discovered = Directory.EnumerateFiles(fullPath, "*", options)
                        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    foreach (var file in discovered)
                    {
                        if (Files.Count >= MaxFiles)
                        {
                            truncated = true;
                            break;
                        }
                        if (TryAddFile(file))
                        {
                            added++;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    unreadable++;
                }

                if (truncated)
                {
                    break;
                }
            }
            else if (File.Exists(fullPath))
            {
                if (Files.Count >= MaxFiles)
                {
                    truncated = true;
                    break;
                }
                if (TryAddFile(fullPath))
                {
                    added++;
                }
            }
            else
            {
                unreadable++;
            }
        }

        if (added > 0)
        {
            ClearResults();
        }

        Notice = truncated
            ? $"Only the first {MaxFiles:N0} files were added. Add fewer files at once to keep the list manageable."
            : unreadable > 0
                ? $"{unreadable} {(unreadable == 1 ? "path" : "paths")} could not be found or opened."
                : string.Empty;

        UpdateFileSummary();
        RaiseFileState();
    }

    /// <summary>
    /// Replaces the file list with the Explorer selection, selects the requested checksum
    /// algorithm (or every algorithm for "all"), and starts computing right away. The user's
    /// persisted algorithm selection is left untouched.
    /// </summary>
    public async Task<bool> RunFromShellAsync(IReadOnlyList<string> paths, string? algorithmId)
    {
        if (paths.Count == 0)
        {
            return false;
        }

        if (IsRunning)
        {
            _main.ShowToast("Checksum tool is busy", "Wait for the current run to finish or cancel it, then try again.", "IconInfo");
            return false;
        }

        Files.Clear();
        _pathSet.Clear();
        Notice = string.Empty;
        ExpectedHash = string.Empty;
        ClearResults();
        UpdateFileSummary();
        RaiseFileState();

        AddPaths(paths);
        if (!HasFiles)
        {
            return false;
        }

        var selectAll = string.Equals(algorithmId, "all", StringComparison.OrdinalIgnoreCase);
        var wanted = selectAll ? null : ChecksumCatalog.Find(algorithmId) ?? ChecksumCatalog.Find("sha256");
        _suppressAlgorithmSave = true;
        try
        {
            foreach (var option in Algorithms)
            {
                option.IsSelected = selectAll || (wanted is not null && option.Definition.Algorithm == wanted.Algorithm);
            }
        }
        finally
        {
            _suppressAlgorithmSave = false;
        }

        if (!IsRunning && Results.Count > 0)
        {
            ClearResults();
        }
        RaiseAlgorithmState();

        if (!CanCompute)
        {
            return false;
        }

        await ComputeAsync();
        return true;
    }

    private bool TryAddFile(string fullPath)
    {
        if (!_pathSet.Add(fullPath))
        {
            return false;
        }

        long size;
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                _pathSet.Remove(fullPath);
                return false;
            }
            size = info.Length;
        }
        catch
        {
            _pathSet.Remove(fullPath);
            return false;
        }

        var name = Path.GetFileName(fullPath);
        if (string.IsNullOrEmpty(name))
        {
            name = fullPath;
        }

        Files.Add(new ChecksumFileItem
        {
            Path = fullPath,
            Name = name,
            Folder = Path.GetDirectoryName(fullPath) ?? string.Empty,
            Size = size
        });
        return true;
    }

    private void AddFiles()
    {
        var initial = Files.Count > 0 ? Path.GetDirectoryName(Files[0].Path) : AppServices.Settings.RecentLocations.FirstOrDefault();
        var picked = DialogHelpers.PickFiles("Choose files to hash", initial);
        if (picked.Length > 0)
        {
            AddPaths(picked);
        }
    }

    private void AddFolder()
    {
        var initial = Files.Count > 0 ? Path.GetDirectoryName(Files[0].Path) : AppServices.Settings.RecentLocations.FirstOrDefault();
        var picked = DialogHelpers.PickFolders("Choose folders to hash", initial);
        if (picked.Length > 0)
        {
            AddPaths(picked);
        }
    }

    private void RemoveFile(ChecksumFileItem item)
    {
        if (!Files.Remove(item))
        {
            return;
        }
        _pathSet.Remove(item.Path);
        Notice = string.Empty;
        ClearResults();
        UpdateFileSummary();
        RaiseFileState();
    }

    private void ClearFiles()
    {
        if (IsRunning || Files.Count == 0)
        {
            return;
        }
        Files.Clear();
        _pathSet.Clear();
        Notice = string.Empty;
        ClearResults();
        UpdateFileSummary();
        RaiseFileState();
    }

    private void UpdateFileSummary()
    {
        if (Files.Count == 0)
        {
            FileSummary = "No files yet";
            return;
        }
        var total = Files.Sum(f => Math.Max(0, f.Size));
        FileSummary = $"{Files.Count:N0} {(Files.Count == 1 ? "file" : "files")} · {PowerPlan.FormatBytes(total)}";
    }

    // ----- Algorithms -----

    private void OnAlgorithmChanged()
    {
        if (!_suppressAlgorithmSave)
        {
            AppServices.Settings.ChecksumAlgorithms = Algorithms
                .Where(a => a.IsSelected)
                .Select(a => a.Definition.Id)
                .ToList();
            AppServices.SaveSettings();
        }

        if (!IsRunning && Results.Count > 0)
        {
            ClearResults();
        }

        RaiseAlgorithmState();
    }

    private void RaiseAlgorithmState()
    {
        UpdateAlgorithmSummary();
        Raise(nameof(SelectedAlgorithmCount));
        Raise(nameof(HasNoAlgorithmSelected));
        Raise(nameof(CanCompute));
        Raise(nameof(RunTitle));
        RaiseCommands();
    }

    private void UpdateAlgorithmSummary()
    {
        AlgorithmSummary = $"{SelectedAlgorithmCount} of {Algorithms.Count} selected";
    }

    private void ApplyDefaultSelection()
    {
        foreach (var option in Algorithms)
        {
            option.IsSelected = ChecksumCatalog.DefaultSelection.Contains(option.Definition.Algorithm);
        }
    }

    private bool IsDefaultSelection() =>
        Algorithms.All(a => a.IsSelected == ChecksumCatalog.DefaultSelection.Contains(a.Definition.Algorithm));

    private void SelectAllAlgorithms()
    {
        _suppressAlgorithmSave = true;
        try
        {
            foreach (var option in Algorithms)
            {
                option.IsSelected = true;
            }
        }
        finally
        {
            _suppressAlgorithmSave = false;
        }

        PersistSelection();
        if (!IsRunning && Results.Count > 0)
        {
            ClearResults();
        }
        RaiseAlgorithmState();
    }

    private void ResetAlgorithms()
    {
        _suppressAlgorithmSave = true;
        try
        {
            ApplyDefaultSelection();
        }
        finally
        {
            _suppressAlgorithmSave = false;
        }

        PersistSelection();
        if (!IsRunning && Results.Count > 0)
        {
            ClearResults();
        }
        RaiseAlgorithmState();
    }

    private void PersistSelection()
    {
        AppServices.Settings.ChecksumAlgorithms = Algorithms
            .Where(a => a.IsSelected)
            .Select(a => a.Definition.Id)
            .ToList();
        AppServices.SaveSettings();
    }

    /// <summary>Re-reads the saved selection after settings are reset elsewhere.</summary>
    public void ReloadFromSettings()
    {
        if (IsRunning)
        {
            return;
        }

        _suppressAlgorithmSave = true;
        try
        {
            var saved = new HashSet<string>(AppServices.Settings.ChecksumAlgorithms ?? [], StringComparer.OrdinalIgnoreCase);
            var useSaved = ChecksumCatalog.All.Any(d => saved.Contains(d.Id));
            foreach (var option in Algorithms)
            {
                option.IsSelected = useSaved
                    ? saved.Contains(option.Definition.Id)
                    : ChecksumCatalog.DefaultSelection.Contains(option.Definition.Algorithm);
            }
        }
        finally
        {
            _suppressAlgorithmSave = false;
        }

        ClearResults();
        RaiseAlgorithmState();
    }

    // ----- Compute -----

    private async Task ComputeAsync()
    {
        if (IsRunning || Files.Count == 0)
        {
            return;
        }

        var algorithms = Algorithms.Where(a => a.IsSelected).Select(a => a.Definition.Algorithm).ToList();
        if (algorithms.Count == 0)
        {
            return;
        }

        var snapshot = Files.ToList();
        var runId = ++_runId;
        using var cts = new CancellationTokenSource();
        _cts = cts;

        Results.Clear();
        StatusText = string.Empty;
        _runTotalBytes = snapshot.Sum(f => Math.Max(0, f.Size));
        _runCompletedBytes = 0;
        _runCurrentFileSize = 0;
        _runFileCount = snapshot.Count;
        _runFileIndex = 0;
        Percent = 0;
        ProgressFile = snapshot[0].Name;
        ProgressDetail = $"File 1 of {snapshot.Count} · {snapshot[0].SizeText}";
        HideExpectedBanner();
        IsRunning = true;
        RaiseResultState();

        var totalStopwatch = Stopwatch.StartNew();
        var failures = 0;
        var completedAll = false;

        // Created on the UI thread, so Report() posts updates back to the UI context.
        var progress = new Progress<long>(bytes => OnFileProgress(runId, bytes));

        try
        {
            for (var index = 0; index < snapshot.Count; index++)
            {
                cts.Token.ThrowIfCancellationRequested();

                var file = snapshot[index];
                _runFileIndex = index;
                _runCurrentFileSize = Math.Max(0, file.Size);
                ProgressFile = file.Name;
                ProgressDetail = $"File {index + 1} of {snapshot.Count} · {file.SizeText}";

                var fileStopwatch = Stopwatch.StartNew();
                try
                {
                    var digests = await ChecksumService.ComputeFileAsync(file.Path, algorithms, progress, cts.Token);
                    fileStopwatch.Stop();
                    var item = new ChecksumResultItem(file, digests, fileStopwatch.Elapsed);
                    item.UpdateExpected(ChecksumMatcher.Normalize(_expectedHash), ChecksumMatcher.IsWellFormed(_expectedHash));
                    Results.Add(item);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
                {
                    failures++;
                    Results.Add(new ChecksumResultItem(file, [], TimeSpan.Zero, DescribeFileError(ex)));
                }

                _runCompletedBytes += _runCurrentFileSize;
                _runFileIndex = index + 1;
                Percent = ComputePercent(_runCompletedBytes);
                RefreshExpectedMatches();
                RaiseResultState();
            }

            completedAll = true;
            totalStopwatch.Stop();
            Percent = 100;
            StatusText = failures == 0
                ? $"Finished in {FormatElapsed(totalStopwatch.Elapsed)} · {snapshot.Count:N0} {(snapshot.Count == 1 ? "file" : "files")} hashed"
                : $"Finished in {FormatElapsed(totalStopwatch.Elapsed)} · {failures} unreadable {(failures == 1 ? "file" : "files")}";

            _main.ShowToast(
                failures == 0 ? "Checksums ready" : "Checksums finished with errors",
                failures == 0
                    ? $"{snapshot.Count:N0} {(snapshot.Count == 1 ? "file" : "files")} · {FormatElapsed(totalStopwatch.Elapsed)}"
                    : $"{failures} {(failures == 1 ? "file" : "files")} could not be read",
                failures == 0 ? "IconCheck" : "IconInfo");
        }
        catch (OperationCanceledException)
        {
            totalStopwatch.Stop();
            StatusText = $"Cancelled after {Results.Count} of {snapshot.Count:N0} files";
        }
        finally
        {
            if (runId == _runId)
            {
                _cts = null;
                IsRunning = false;
                if (completedAll)
                {
                    Percent = 100;
                }
                RaiseResultState();
                RaiseCommands();
            }
        }
    }

    private void OnFileProgress(int runId, long bytes)
    {
        if (runId != _runId || !IsRunning)
        {
            return;
        }

        var current = Math.Clamp(bytes, 0, _runCurrentFileSize);
        var cumulative = _runCompletedBytes + current;
        Double percent;
        if (_runTotalBytes > 0)
        {
            percent = cumulative * 100.0 / _runTotalBytes;
        }
        else
        {
            var fraction = _runCurrentFileSize > 0 ? (double)current / _runCurrentFileSize : 0;
            percent = _runFileCount > 0 ? (_runFileIndex + fraction) / _runFileCount * 100.0 : 0;
        }
        Percent = percent;
    }

    private double ComputePercent(long completedBytes)
    {
        if (_runTotalBytes > 0)
        {
            return completedBytes * 100.0 / _runTotalBytes;
        }
        return _runFileCount > 0 ? _runFileIndex * 100.0 / _runFileCount : 0;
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
        ProgressFile = string.Empty;
        ProgressDetail = string.Empty;
        HideExpectedBanner();
        RaiseResultState();
    }

    private static string DescribeFileError(Exception ex) => ex switch
    {
        FileNotFoundException => "The file no longer exists.",
        DirectoryNotFoundException => "The folder no longer exists.",
        UnauthorizedAccessException => "Access was denied. Check the file's permissions.",
        IOException => "The file could not be read. It may be in use by another program.",
        _ => "The file could not be read."
    };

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

    // ----- Expected hash -----

    private void RefreshExpectedMatches()
    {
        var normalized = ChecksumMatcher.Normalize(_expectedHash);
        var wellFormed = ChecksumMatcher.IsWellFormed(_expectedHash);
        foreach (var result in Results)
        {
            result.UpdateExpected(normalized, wellFormed);
        }

        if (Results.Count == 0 || !wellFormed)
        {
            HideExpectedBanner();
            return;
        }

        var matchedFiles = 0;
        var candidates = 0;
        foreach (var result in Results)
        {
            if (result.HasMatch)
            {
                matchedFiles++;
                candidates++;
            }
            else if (result.ShowNoMatch)
            {
                candidates++;
            }
        }

        ShowExpectedBanner = true;
        if (matchedFiles > 0)
        {
            ExpectedBannerMatched = true;
            ExpectedBannerTitle = matchedFiles == 1 ? "Expected hash verified" : $"Expected hash verified for {matchedFiles} files";
            ExpectedBannerDetail = candidates <= 1
                ? "1 file matches the pasted hash."
                : $"{matchedFiles} of {candidates} candidates match the pasted hash.";
        }
        else if (candidates > 0)
        {
            ExpectedBannerMatched = false;
            ExpectedBannerTitle = "No match";
            ExpectedBannerDetail = candidates == 1
                ? "The file doesn't match the expected hash."
                : $"None of the {candidates} candidates match the expected hash.";
        }
        else
        {
            ExpectedBannerMatched = false;
            ExpectedBannerTitle = "Hash length not recognized";
            ExpectedBannerDetail = $"No result uses a {normalized.Length}-character hash. Select the algorithm that produced this value.";
        }
    }

    private void HideExpectedBanner()
    {
        ShowExpectedBanner = false;
        ExpectedBannerMatched = false;
        ExpectedBannerTitle = string.Empty;
        ExpectedBannerDetail = string.Empty;
    }

    // ----- Clipboard -----

    private void CopyHash(ChecksumResultRow row)
    {
        try
        {
            Clipboard.SetText(row.Hex);
            _main.ShowToast("Hash copied", $"{row.Name} · {row.Digest.Hex[..Math.Min(16, row.Digest.Hex.Length)]}…", "IconCopy");
        }
        catch
        {
            // Clipboard can be locked by another process.
        }
    }

    private void CopyAll(ChecksumResultItem item)
    {
        if (!item.HasRows)
        {
            return;
        }

        try
        {
            Clipboard.SetText(item.BuildClipboardText());
            _main.ShowToast("Hashes copied", $"{item.FileName} · {item.Rows.Count} {(item.Rows.Count == 1 ? "hash" : "hashes")}", "IconCopy");
        }
        catch
        {
            // Clipboard can be locked by another process.
        }
    }

    // ----- State helpers -----

    private void RaiseFileState()
    {
        Raise(nameof(HasFiles));
        Raise(nameof(CanCompute));
        Raise(nameof(ShowEmptyState));
        Raise(nameof(RunTitle));
        RaiseCommands();
    }

    private void RaiseResultState()
    {
        Raise(nameof(HasResults));
        Raise(nameof(ShowEmptyState));
        Raise(nameof(ShowWaitingState));
        Raise(nameof(ResultsSubtitle));
        Raise(nameof(CanCompute));
        UpdateResultsSubtitle();
        RaiseCommands();
    }

    private void UpdateResultsSubtitle()
    {
        if (IsRunning)
        {
            ResultsSubtitle = Results.Count == 0
                ? $"Hashing {_runFileCount:N0} {(_runFileCount == 1 ? "file" : "files")}…"
                : $"{Results.Count:N0} of {_runFileCount:N0} files done";
            return;
        }

        if (Results.Count == 0)
        {
            ResultsSubtitle = "No checksums yet";
            return;
        }

        var hashCount = Results.Sum(r => r.Rows.Count);
        var filesWord = Results.Count == 1 ? "file" : "files";
        var hashesWord = hashCount == 1 ? "hash" : "hashes";
        ResultsSubtitle = $"{Results.Count:N0} {filesWord} · {hashCount:N0} {hashesWord}";
    }

    private void RaiseCommands()
    {
        (AddFilesCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (AddFolderCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (RemoveFileCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ClearFilesCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (SelectAllAlgorithmsCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ResetAlgorithmsCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ClearExpectedCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ComputeCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (CancelCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ClearResultsCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }
}
