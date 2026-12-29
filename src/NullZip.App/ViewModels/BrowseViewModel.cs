using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using System.Windows.Media;
using NullZip.App.Infrastructure;
using NullZip.App.Services;
using NullZip.App.Views;
using NullZip.Core.Engine;
using NullZip.Core.Models;
using NullZip.Core.Power;
using NullZip.Core.Worker;

namespace NullZip.App.ViewModels;

public sealed class EntryRow
{
    public EntryRow(ArchiveEntryInfo info, string key, string name, bool isSynthetic, string locationText, string displayLocation)
    {
        Info = info;
        Key = key;
        Name = name;
        IsSynthetic = isSynthetic;
        LocationText = locationText;
        DisplayLocation = displayLocation;
    }

    public ArchiveEntryInfo Info { get; }
    public string Key { get; }
    public string Name { get; }
    public bool IsSynthetic { get; }
    public string LocationText { get; }
    public string DisplayLocation { get; }
    public bool IsDirectory => Info.IsDirectory;
    public bool IsFile => !Info.IsDirectory;
    public bool IsEncrypted => Info.IsEncrypted;
    public bool IsLink => !string.IsNullOrEmpty(Info.LinkTarget);
    public long Size => Info.Size;
    public long CompressedSize => Info.CompressedSize;

    public string SizeText => IsDirectory || !Info.SizeKnown ? "—" : PowerPlan.FormatBytes(Info.Size);
    public string CompressedText => IsDirectory || Info.CompressedSize <= 0 ? "—" : PowerPlan.FormatBytes(Info.CompressedSize);
    public string RatioText
    {
        get
        {
            if (IsDirectory || !Info.SizeKnown || Info.Size <= 0 || Info.CompressedSize <= 0)
            {
                return "—";
            }
            var ratio = (double)Info.CompressedSize / Info.Size * 100.0;
            return ratio >= 999 ? ">999%" : $"{ratio:0}%";
        }
    }

    public string ModifiedText => Info.LastModified is { } stamp ? stamp.ToLocalTime().ToString("yyyy-MM-dd  HH:mm") : "—";
    public string TypeText => IsDirectory ? "Folder" : IsLink ? "Link" : IsEncrypted ? "Encrypted file" : "File";
    public Geometry? Icon => System.Windows.Application.Current?.TryFindResource(IsDirectory ? "IconFolder" : "IconFile") as Geometry;
}

public sealed class BrowseViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private ArchiveInspection? _inspection;
    private string? _archivePath;
    private string? _password;
    private bool _isArchiveLoaded;
    private bool _isLoading;
    private string _loadError = string.Empty;
    private string _currentFolder = string.Empty;
    private string _searchQuery = string.Empty;
    private List<EntryRow> _selectedRows = [];
    private bool _isFavorite;
    private bool _passwordRejected;

    public BrowseViewModel(MainViewModel main)
    {
        _main = main;
        OpenCommand = new AsyncRelayCommand(OpenAsync);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => _archivePath is not null && !IsLoading);
        UpCommand = new RelayCommand(GoUp, () => CanGoUp);
        OpenEntryCommand = new RelayCommand(p => OpenEntry(p as EntryRow));
        ExtractAllCommand = new AsyncRelayCommand(() => ExtractAsync(all: true), () => IsArchiveLoaded && !IsLoading);
        ExtractSelectedCommand = new AsyncRelayCommand(() => ExtractAsync(all: false), () => IsArchiveLoaded && !IsLoading && _selectedRows.Count > 0);
        TestCommand = new AsyncRelayCommand(TestAsync, () => IsArchiveLoaded && !IsLoading);
        CloseCommand = new RelayCommand(Close, () => _archivePath is not null);
        ToggleFavoriteCommand = new RelayCommand(ToggleFavorite, () => IsArchiveLoaded);
        CopyPathCommand = new RelayCommand(CopyArchivePath, () => _archivePath is not null);
        AppServices.Jobs.JobFinished += OnJobFinished;
    }

    public ObservableCollection<EntryRow> VisibleEntries { get; } = [];

    // ----- Archive state -----
    public bool IsArchiveLoaded
    {
        get => _isArchiveLoaded;
        private set
        {
            if (Set(ref _isArchiveLoaded, value))
            {
                RaiseStateFlags();
                RaiseCommands();
            }
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (Set(ref _isLoading, value))
            {
                Raise(nameof(ShowLoading));
                Raise(nameof(ShowEmptyStart));
                Raise(nameof(ShowBrowseContent));
                RaiseCommands();
            }
        }
    }

    public string LoadError
    {
        get => _loadError;
        private set
        {
            if (Set(ref _loadError, value))
            {
                Raise(nameof(HasLoadError));
                Raise(nameof(ShowLoadError));
                Raise(nameof(ShowEmptyStart));
                Raise(nameof(ShowBrowseContent));
            }
        }
    }

    public bool HasLoadError => !string.IsNullOrWhiteSpace(LoadError);
    public bool ShowLoading => IsLoading;
    public bool ShowLoadError => !IsLoading && HasLoadError;
    public bool ShowEmptyStart => !IsLoading && !HasLoadError && !IsArchiveLoaded;
    public bool ShowBrowseContent => !IsLoading && !HasLoadError && IsArchiveLoaded;

    public string FailedArchiveName => _archivePath is null ? "archive" : Path.GetFileName(_archivePath);
    public string StartTitle => "Open an archive to begin";

    public string ArchiveName => _archivePath is null ? string.Empty : Path.GetFileName(_archivePath);
    public string ArchivePath => _archivePath ?? string.Empty;
    public string ArchiveLocation => _inspection?.ArchivePath ?? _archivePath ?? string.Empty;
    public string FormatName => _inspection?.FormatName ?? string.Empty;
    public string ArchiveSizeText => _inspection is null ? string.Empty : PowerPlan.FormatBytes(_inspection.ArchiveSize);
    public string EntryCountText => _inspection is null ? string.Empty : $"{_inspection.EntryCount} {(EntryCount == 1 ? "entry" : "entries")}";
    private int EntryCount => _inspection?.EntryCount ?? 0;
    public string TotalSizeText => _inspection is null
        ? string.Empty
        : _inspection.SizeKnown ? PowerPlan.FormatBytes(_inspection.TotalUncompressedSize) : "—";
    public string RatioText
    {
        get
        {
            if (_inspection is null || !_inspection.SizeKnown || _inspection.TotalUncompressedSize <= 0)
            {
                return string.Empty;
            }
            var ratio = (double)_inspection.ArchiveSize / _inspection.TotalUncompressedSize * 100.0;
            return ratio >= 999 ? ">999% of original size" : $"{ratio:0}% of original size";
        }
    }

    public bool IsEncrypted => _inspection?.IsEncrypted ?? false;
    public bool IsSolid => _inspection?.IsSolid ?? false;
    public bool HasWarning => !string.IsNullOrWhiteSpace(_inspection?.Warning);
    public string WarningText => _inspection?.Warning ?? string.Empty;

    public bool IsFavorite
    {
        get => _isFavorite;
        private set => Set(ref _isFavorite, value);
    }

    // ----- Folder / search state -----
    public string CurrentFolder
    {
        get => _currentFolder;
        private set
        {
            if (Set(ref _currentFolder, value))
            {
                Raise(nameof(CanGoUp));
                Raise(nameof(FolderLabel));
                Raise(nameof(LocationPath));
                (UpCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    public bool CanGoUp => CurrentFolder.Length > 0;
    public string FolderLabel => CurrentFolder.Length == 0 ? "Archive root" : "/" + CurrentFolder;
    public string LocationPath => CurrentFolder.Length == 0 ? "/" : "/" + CurrentFolder;

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (Set(ref _searchQuery, value ?? string.Empty))
            {
                RebuildRows();
            }
        }
    }

    public bool IsSearching => !string.IsNullOrWhiteSpace(SearchQuery);
    public bool HasRows => VisibleEntries.Count > 0;
    public bool ShowEmptyFolder => IsArchiveLoaded && VisibleEntries.Count == 0;
    public string EmptyFolderText => IsSearching ? "No entries match your search." : "This folder is empty.";
    public string VisibleCountText
    {
        get
        {
            if (!IsArchiveLoaded)
            {
                return string.Empty;
            }
            if (IsSearching)
            {
                return VisibleEntries.Count == 1 ? "1 match" : $"{VisibleEntries.Count} matches";
            }
            return VisibleEntries.Count == 1 ? "1 item" : $"{VisibleEntries.Count} items";
        }
    }

    public bool HasSelection => _selectedRows.Count > 0;
    public string SelectionSummary => _selectedRows.Count > 0 ? $"{_selectedRows.Count} selected" : "Nothing selected";

    public ICommand OpenCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand UpCommand { get; }
    public ICommand OpenEntryCommand { get; }
    public ICommand ExtractAllCommand { get; }
    public ICommand ExtractSelectedCommand { get; }
    public ICommand TestCommand { get; }
    public ICommand CloseCommand { get; }
    public ICommand ToggleFavoriteCommand { get; }
    public ICommand CopyPathCommand { get; }

    /// <summary>Runs the same destination and Power Draw prompts as the Extract all button.</summary>
    public Task PromptExtractAllAsync() => ExtractAsync(all: true);

    public async Task OpenArchiveAsync(string path, string? password = null, bool promptOnPasswordError = true)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch
        {
            LoadError = "That path isn't valid.";
            return;
        }

        _archivePath = fullPath;
        _inspection = null;
        _password = password;
        _passwordRejected = false;
        IsArchiveLoaded = false;
        LoadError = string.Empty;
        IsLoading = true;
        RaiseHeader();

        try
        {
            var inspection = await AppServices.Engine.InspectAsync(fullPath, password);
            _inspection = inspection;
            _password = password;
            CurrentFolder = string.Empty;
            _searchQuery = string.Empty;
            Raise(nameof(SearchQuery));
            IsFavorite = AppServices.Settings.Favorites.Any(p => string.Equals(p, fullPath, StringComparison.OrdinalIgnoreCase));
            IsLoading = false;
            IsArchiveLoaded = true;
            RebuildRows();
            RaiseHeader();

            if (inspection.IsEncrypted && string.IsNullOrEmpty(password))
            {
                LoadError = string.Empty;
            }

            AppServices.Settings.RememberRecent(AppServices.Settings.RecentArchives, fullPath);
            AppServices.SaveSettings();
            _main.Home.Refresh();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var archiveName = Path.GetFileName(fullPath);
            if (promptOnPasswordError && ArchiveErrorFormatter.IsPasswordRelated(ex))
            {
                var retry = password is not null;
                var entered = PasswordDialog.Prompt(System.Windows.Application.Current?.MainWindow, archiveName, retry);
                if (entered is not null)
                {
                    IsLoading = false;
                    await OpenArchiveAsync(fullPath, entered, promptOnPasswordError: true);
                    return;
                }

                LoadError = "This archive is encrypted and needs a password to open.";
            }
            else
            {
                LoadError = ArchiveErrorFormatter.Describe(ex);
            }

            _inspection = null;
            _password = null;
            IsLoading = false;
            IsArchiveLoaded = false;
            ClearRows();
            RaiseHeader();
        }
        finally
        {
            IsLoading = false;
        }
    }

    public void UpdateSelection(IEnumerable<EntryRow> rows)
    {
        _selectedRows = rows.ToList();
        Raise(nameof(HasSelection));
        Raise(nameof(SelectionSummary));
        RaiseCommands();
    }

    public void SyncFavoriteState()
    {
        IsFavorite = _archivePath is not null && AppServices.Settings.Favorites.Any(p => string.Equals(p, _archivePath, StringComparison.OrdinalIgnoreCase));
    }

    private async Task OpenAsync()
    {
        var initial = _archivePath is not null ? Path.GetDirectoryName(_archivePath) : AppServices.Settings.RecentArchives.FirstOrDefault() is { } recent ? Path.GetDirectoryName(recent) : null;
        var picked = DialogHelpers.PickArchive("Open archive", initial);
        if (picked is not null)
        {
            await OpenArchiveAsync(picked);
        }
    }

    private async Task RefreshAsync()
    {
        if (_archivePath is not null)
        {
            await OpenArchiveAsync(_archivePath, _password, promptOnPasswordError: false);
        }
    }

    private void GoUp()
    {
        if (!CanGoUp)
        {
            return;
        }

        var index = CurrentFolder.LastIndexOf('/');
        CurrentFolder = index > 0 ? CurrentFolder[..index] : string.Empty;
        RebuildRows();
    }

    private void OpenEntry(EntryRow? row)
    {
        if (row is null || !row.IsDirectory)
        {
            return;
        }

        CurrentFolder = row.Key;
        _searchQuery = string.Empty;
        Raise(nameof(SearchQuery));
        RebuildRows();
    }

    private void Close()
    {
        _archivePath = null;
        _inspection = null;
        _password = null;
        _passwordRejected = false;
        IsArchiveLoaded = false;
        LoadError = string.Empty;
        CurrentFolder = string.Empty;
        _searchQuery = string.Empty;
        Raise(nameof(SearchQuery));
        ClearRows();
        RaiseHeader();
        RaiseCommands();
    }

    private void ToggleFavorite()
    {
        if (_archivePath is null)
        {
            return;
        }

        var favorites = AppServices.Settings.Favorites;
        var existing = favorites.FirstOrDefault(p => string.Equals(p, _archivePath, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            favorites.Remove(existing);
            _main.ShowToast("Removed from favorites", Path.GetFileName(_archivePath), "IconStar");
        }
        else
        {
            favorites.Insert(0, _archivePath);
            _main.ShowToast("Pinned to favorites", Path.GetFileName(_archivePath), "IconStar");
        }

        AppServices.SaveSettings();
        IsFavorite = existing is null;
        _main.Home.Refresh();
        RaiseCommands();
    }

    private void CopyArchivePath()
    {
        if (_archivePath is null)
        {
            return;
        }

        try
        {
            System.Windows.Clipboard.SetText(_archivePath);
            _main.ShowToast("Path copied", Path.GetFileName(_archivePath), "IconCopy");
        }
        catch
        {
            // Clipboard can be locked by another process.
        }
    }

    /// <summary>
    /// Extracts every entry into a chosen destination without showing the folder picker.
    /// Used by the Explorer "Extract Here" and "Extract to" actions. Returns false when the
    /// archive is not loaded, its password prompt was cancelled, or Power Draw was dismissed.
    /// </summary>
    public bool QueueExtractAllTo(string archivePath, string destination)
    {
        if (_inspection is null || _archivePath is null || !IsArchiveLoaded || string.IsNullOrWhiteSpace(destination))
        {
            return false;
        }

        string requestedPath;
        try
        {
            requestedPath = Path.GetFullPath(archivePath);
        }
        catch
        {
            return false;
        }

        if (!string.Equals(requestedPath, _archivePath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return QueueExtract(destination, selectedKeys: null);
    }

    private Task ExtractAsync(bool all)
    {
        if (_inspection is null || _archivePath is null)
        {
            return Task.CompletedTask;
        }

        List<string>? selectedKeys = null;
        if (!all)
        {
            selectedKeys = _selectedRows.Select(r => r.Key).ToList();
            if (selectedKeys.Count == 0)
            {
                return Task.CompletedTask;
            }
        }

        var initial = Path.GetDirectoryName(_archivePath);
        var destination = DialogHelpers.PickFolder("Choose where to extract", initial);
        if (destination is null)
        {
            return Task.CompletedTask;
        }

        QueueExtract(destination, selectedKeys);
        return Task.CompletedTask;
    }

    private bool QueueExtract(string destination, List<string>? selectedKeys)
    {
        if (_inspection is null || _archivePath is null)
        {
            return false;
        }

        var scope = selectedKeys is null
            ? "All entries"
            : $"{selectedKeys.Count} selected {(selectedKeys.Count == 1 ? "item" : "items")}";
        if (!EnsurePassword())
        {
            return false;
        }

        var mode = PowerDrawDialog.Prompt(
            System.Windows.Application.Current?.MainWindow,
            $"Extract {ArchiveName}",
            $"{scope}  →  {destination}",
            JobKind.Extract,
            AppServices.Settings);
        if (mode is null)
        {
            return false;
        }

        var settings = AppServices.Settings;
        var request = new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = _archivePath,
            OutputPath = destination,
            Password = _password,
            SelectedEntries = selectedKeys,
            Overwrite = settings.OverwriteExisting,
            PreserveFileTime = settings.PreserveTimestamps,
            PowerMode = mode.Value.ToString(),
            BufferSizeKb = settings.BufferSizeKb
        };

        AppServices.Jobs.Enqueue(request, $"Extract {ArchiveName}", destination, mode.Value);
        settings.RememberRecent(settings.RecentLocations, destination);
        AppServices.SaveSettings();
        _main.ShowToast("Extraction queued", $"{ArchiveName} · {mode.Value}", "IconExtract");
        _main.Navigate(NavPage.Queue);
        return true;
    }

    private async Task TestAsync()
    {
        if (_inspection is null || _archivePath is null)
        {
            return;
        }

        if (!EnsurePassword())
        {
            return;
        }

        var mode = PowerDrawDialog.Prompt(
            System.Windows.Application.Current?.MainWindow,
            $"Test {ArchiveName}",
            $"{EntryCountText} · verify integrity and checksums",
            JobKind.Test,
            AppServices.Settings);
        if (mode is null)
        {
            return;
        }

        var settings = AppServices.Settings;
        var request = new WorkerRequest
        {
            Operation = WorkerOperation.Test,
            InputPath = _archivePath,
            Password = _password,
            PowerMode = mode.Value.ToString(),
            BufferSizeKb = settings.BufferSizeKb
        };

        AppServices.Jobs.Enqueue(request, $"Test {ArchiveName}", Path.GetDirectoryName(_archivePath) ?? string.Empty, mode.Value);
        _main.ShowToast("Integrity test queued", $"{ArchiveName} · {mode.Value}", "IconShield");
        _main.Navigate(NavPage.Queue);
    }

    private bool EnsurePassword()
    {
        if (_inspection is null || !_inspection.IsEncrypted || !string.IsNullOrEmpty(_password))
        {
            return true;
        }

        var entered = PasswordDialog.Prompt(
            System.Windows.Application.Current?.MainWindow,
            ArchiveName,
            _passwordRejected);
        if (string.IsNullOrEmpty(entered))
        {
            return false;
        }

        _password = entered;
        _passwordRejected = false;
        return true;
    }

    private void OnJobFinished(JobItem job)
    {
        if (job.Status != JobStatus.Failed || _archivePath is null)
        {
            return;
        }
        if (job.Request.Operation is not (WorkerOperation.Extract or WorkerOperation.Test))
        {
            return;
        }

        var input = job.Request.InputPath;
        if (string.IsNullOrWhiteSpace(input))
        {
            return;
        }

        string fullInput;
        try
        {
            fullInput = Path.GetFullPath(input);
        }
        catch
        {
            return;
        }

        if (!string.Equals(fullInput, _archivePath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var message = job.Message ?? string.Empty;
        if (message.Contains("password", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("encrypt", StringComparison.OrdinalIgnoreCase))
        {
            // Let the next Extract or Test ask again, flagging the previous attempt as incorrect.
            _password = null;
            _passwordRejected = true;
        }
    }

    private void RebuildRows()
    {
        VisibleEntries.Clear();
        if (_inspection is not null)
        {
            if (IsSearching)
            {
                var query = SearchQuery.Trim();
                var rows = _inspection.Entries
                    .Where(e => !string.IsNullOrEmpty(e.Key) && e.Key.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(e => e.IsDirectory)
                    .ThenBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
                    .Take(1000)
                    .Select(e =>
                    {
                        var normalized = e.Key.Replace('\\', '/').TrimEnd('/');
                        var name = normalized.Split('/').LastOrDefault() ?? normalized;
                        var parent = normalized.Contains('/') ? normalized[..normalized.LastIndexOf('/')] : string.Empty;
                        return new EntryRow(e, e.Key, name, isSynthetic: false, locationText: parent, displayLocation: "/" + parent);
                    });
                foreach (var row in rows)
                {
                    VisibleEntries.Add(row);
                }
            }
            else
            {
                var prefix = CurrentFolder.Length == 0 ? string.Empty : CurrentFolder + "/";
                var folders = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var files = new List<EntryRow>();

                foreach (var entry in _inspection.Entries)
                {
                    var key = entry.Key.Replace('\\', '/').TrimEnd('/');
                    if (key.Length == 0 || !key.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var rest = key[prefix.Length..];
                    if (rest.Length == 0)
                    {
                        continue;
                    }

                    var slash = rest.IndexOf('/');
                    if (slash >= 0)
                    {
                        var folderName = rest[..slash];
                        folders[prefix + folderName] = folderName;
                    }
                    else if (entry.IsDirectory)
                    {
                        folders[prefix + rest] = rest;
                    }
                    else
                    {
                        files.Add(new EntryRow(entry, entry.Key, rest, isSynthetic: false, locationText: string.Empty, displayLocation: string.Empty));
                    }
                }

                foreach (var folder in folders)
                {
                    var info = new ArchiveEntryInfo(folder.Key + "/", true, 0, 0, null, false, false);
                    VisibleEntries.Add(new EntryRow(info, folder.Key, folder.Value, isSynthetic: true, locationText: string.Empty, displayLocation: string.Empty));
                }

                foreach (var file in files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                {
                    VisibleEntries.Add(file);
                }
            }
        }

        _selectedRows = [];
        Raise(nameof(HasRows));
        Raise(nameof(ShowEmptyFolder));
        Raise(nameof(EmptyFolderText));
        Raise(nameof(VisibleCountText));
        Raise(nameof(IsSearching));
        Raise(nameof(HasSelection));
        Raise(nameof(SelectionSummary));
        RaiseCommands();
    }

    private void ClearRows()
    {
        VisibleEntries.Clear();
        _selectedRows = [];
        Raise(nameof(HasRows));
        Raise(nameof(ShowEmptyFolder));
        Raise(nameof(VisibleCountText));
        Raise(nameof(HasSelection));
        Raise(nameof(SelectionSummary));
    }

    private void RaiseStateFlags()
    {
        Raise(nameof(ShowLoading));
        Raise(nameof(ShowLoadError));
        Raise(nameof(ShowEmptyStart));
        Raise(nameof(ShowBrowseContent));
        Raise(nameof(HasLoadError));
        Raise(nameof(FailedArchiveName));
    }

    private void RaiseHeader()
    {
        Raise(nameof(ArchiveName));
        Raise(nameof(ArchivePath));
        Raise(nameof(ArchiveLocation));
        Raise(nameof(FormatName));
        Raise(nameof(ArchiveSizeText));
        Raise(nameof(EntryCountText));
        Raise(nameof(TotalSizeText));
        Raise(nameof(RatioText));
        Raise(nameof(IsEncrypted));
        Raise(nameof(IsSolid));
        Raise(nameof(HasWarning));
        Raise(nameof(WarningText));
        Raise(nameof(IsFavorite));
        Raise(nameof(FolderLabel));
        Raise(nameof(LocationPath));
        Raise(nameof(CanGoUp));
        Raise(nameof(VisibleCountText));
        Raise(nameof(ShowEmptyFolder));
        Raise(nameof(EmptyFolderText));
        RaiseStateFlags();
    }

    private void RaiseCommands()
    {
        (RefreshCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (UpCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ExtractAllCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (ExtractSelectedCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (TestCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (CloseCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ToggleFavoriteCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (CopyPathCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }
}
