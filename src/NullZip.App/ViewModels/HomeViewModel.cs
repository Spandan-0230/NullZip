using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using System.Windows.Media;
using NullZip.App.Infrastructure;
using NullZip.App.Services;
using NullZip.App.Views;
using NullZip.Core.Models;
using NullZip.Core.Power;
using NullZip.Core.Worker;

namespace NullZip.App.ViewModels;

public sealed class LibraryItem
{
    public required string Path { get; init; }
    public string Name => System.IO.Path.GetFileName(Path);
    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? string.Empty;
    public string FormatLabel { get; init; } = string.Empty;
    public string SizeText { get; init; } = string.Empty;
    public bool Exists => File.Exists(Path);
    public Geometry? Icon => System.Windows.Application.Current?.TryFindResource("IconArchive") as Geometry;
    public string MissingLabel => Exists ? string.Empty : "Missing";
}

public sealed class HomeViewModel : ObservableObject
{
    private readonly MainViewModel _main;

    public HomeViewModel(MainViewModel main)
    {
        _main = main;
        OpenArchiveCommand = new AsyncRelayCommand(OpenArchiveAsync);
        ExtractArchiveCommand = new AsyncRelayCommand(ExtractArchiveAsync);
        CreateArchiveCommand = new RelayCommand(() => _main.Navigate(NavPage.Create));
        OpenRecentCommand = new RelayCommand(p => { if (p is string path) _ = _main.OpenArchiveInBrowseAsync(path); });
        OpenFavoriteCommand = new RelayCommand(p => { if (p is string path) _ = _main.OpenArchiveInBrowseAsync(path); });
        UnpinCommand = new RelayCommand(p => Unpin(p as string));
        ClearRecentsCommand = new RelayCommand(ClearRecents);
        Refresh();
    }

    public ObservableCollection<LibraryItem> Recents { get; } = [];
    public ObservableCollection<LibraryItem> Favorites { get; } = [];

    public bool HasRecents => Recents.Count > 0;
    public bool HasFavorites => Favorites.Count > 0;
    public bool HasNothingRecent => Recents.Count == 0 && Favorites.Count == 0;

    public string PowerDefaultText
    {
        get
        {
            var plan = PowerPlanner.Create(AppServices.Settings.ResolveDefaultPowerMode());
            return $"{plan.Name} · {plan.CpuPercent}% · {plan.ThreadSummary}";
        }
    }

    public string RecentCountText => Recents.Count == 1 ? "1 archive" : $"{Recents.Count} archives";
    public string FavoriteCountText => Favorites.Count == 1 ? "1 pinned" : $"{Favorites.Count} pinned";

    public ICommand OpenArchiveCommand { get; }
    public ICommand ExtractArchiveCommand { get; }
    public ICommand CreateArchiveCommand { get; }
    public ICommand OpenRecentCommand { get; }
    public ICommand OpenFavoriteCommand { get; }
    public ICommand UnpinCommand { get; }
    public ICommand ClearRecentsCommand { get; }

    public void Refresh()
    {
        Recents.Clear();
        foreach (var path in AppServices.Settings.RecentArchives)
        {
            Recents.Add(CreateItem(path));
        }

        Favorites.Clear();
        foreach (var path in AppServices.Settings.Favorites)
        {
            Favorites.Add(CreateItem(path));
        }

        Raise(nameof(HasRecents));
        Raise(nameof(HasFavorites));
        Raise(nameof(HasNothingRecent));
        Raise(nameof(RecentCountText));
        Raise(nameof(FavoriteCountText));
        Raise(nameof(PowerDefaultText));
    }

    public void HandleDroppedPaths(IEnumerable<string> paths)
    {
        var list = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0)
        {
            return;
        }

        if (list.Count == 1 && File.Exists(list[0]) && ArchiveFormatCatalog.IsSupportedArchiveExtension(list[0]))
        {
            _ = _main.OpenArchiveInBrowseAsync(list[0]);
            return;
        }

        _main.Navigate(NavPage.Create);
        _main.Create.AddSources(list);
    }

    private async Task OpenArchiveAsync()
    {
        var archive = DialogHelpers.PickArchive();
        if (archive is not null)
        {
            await _main.OpenArchiveInBrowseAsync(archive);
        }
    }

    private async Task ExtractArchiveAsync()
    {
        var archive = DialogHelpers.PickArchive("Choose an archive to extract");
        if (archive is null)
        {
            return;
        }

        var destination = DialogHelpers.PickFolder("Choose where to extract", Path.GetDirectoryName(archive));
        if (destination is null)
        {
            return;
        }

        var mode = PowerDrawDialog.Prompt(
            System.Windows.Application.Current?.MainWindow,
            $"Extract {Path.GetFileName(archive)}",
            $"All entries  →  {destination}",
            JobKind.Extract,
            AppServices.Settings);
        if (mode is null)
        {
            return;
        }

        var settings = AppServices.Settings;
        var request = new WorkerRequest
        {
            Operation = WorkerOperation.Extract,
            InputPath = archive,
            OutputPath = destination,
            Overwrite = settings.OverwriteExisting,
            PreserveFileTime = settings.PreserveTimestamps,
            PowerMode = mode.Value.ToString(),
            BufferSizeKb = settings.BufferSizeKb
        };

        AppServices.Jobs.Enqueue(request, $"Extract {Path.GetFileName(archive)}", destination, mode.Value);
        settings.RememberRecent(settings.RecentLocations, destination);
        AppServices.SaveSettings();
        _main.ShowToast("Extraction queued", $"{Path.GetFileName(archive)} · {mode.Value}", "IconExtract");
        _main.Navigate(NavPage.Queue);
    }

    private void Unpin(string? path)
    {
        if (path is null)
        {
            return;
        }

        AppServices.Settings.Favorites.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        AppServices.SaveSettings();
        Refresh();
        _main.Browse.SyncFavoriteState();
    }

    private void ClearRecents()
    {
        AppServices.Settings.RecentArchives.Clear();
        AppServices.SaveSettings();
        Refresh();
    }

    private static LibraryItem CreateItem(string path)
    {
        var info = new FileInfo(path);
        var extension = info.Extension.TrimStart('.').ToUpperInvariant();
        return new LibraryItem
        {
            Path = path,
            FormatLabel = string.IsNullOrEmpty(extension) ? "ARCHIVE" : extension,
            SizeText = info.Exists ? PowerPlan.FormatBytes(info.Length) : "—"
        };
    }
}
