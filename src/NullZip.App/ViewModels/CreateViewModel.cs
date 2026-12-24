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

public sealed class SourceItem
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    public required string Detail { get; init; }
    public bool IsDirectory { get; init; }
    public Geometry? Icon => System.Windows.Application.Current?.TryFindResource(IsDirectory ? "IconFolder" : "IconFile") as Geometry;
}

public sealed class CreateViewModel : ObservableObject
{
    private static readonly string[] LevelNames =
    [
        "Store", "Fastest", "Very fast", "Fast", "Quick", "Balanced", "Good", "Strong", "Very strong", "Maximum"
    ];

    private readonly MainViewModel _main;
    private ArchiveFormatOption _selectedFormat;
    private int _compressionLevel;
    private string _outputPath = string.Empty;
    private bool _outputTouched;
    private bool _updatingOutput;
    private string _validationMessage = string.Empty;
    private string _sourceSummary = "No sources yet";

    public CreateViewModel(MainViewModel main)
    {
        _main = main;
        _selectedFormat = ArchiveFormatCatalog.Creatable.FirstOrDefault(f =>
            string.Equals(f.Id, AppServices.Settings.DefaultFormat, StringComparison.OrdinalIgnoreCase))
            ?? ArchiveFormatCatalog.Creatable[0];
        _compressionLevel = Math.Clamp(AppServices.Settings.DefaultCompressionLevel, 1, 9);

        AddFilesCommand = new RelayCommand(AddFiles);
        AddFolderCommand = new RelayCommand(AddFolder);
        RemoveSourceCommand = new RelayCommand(p => { if (p is SourceItem item) RemoveSource(item); });
        ClearSourcesCommand = new RelayCommand(ClearSources);
        BrowseOutputCommand = new RelayCommand(BrowseOutput);
        CreateCommand = new RelayCommand(Create, () => CanCreate);
    }

    public IReadOnlyList<ArchiveFormatOption> Formats => ArchiveFormatCatalog.Creatable;
    public ObservableCollection<SourceItem> Sources { get; } = [];

    public ArchiveFormatOption SelectedFormat
    {
        get => _selectedFormat;
        set
        {
            if (value is null || !Set(ref _selectedFormat, value))
            {
                return;
            }

            if (_outputTouched && !string.IsNullOrWhiteSpace(OutputPath))
            {
                var oldExt = Formats.FirstOrDefault(f => f.Id != value.Id && OutputPath.EndsWith(f.Extension, StringComparison.OrdinalIgnoreCase))?.Extension;
                if (oldExt is not null)
                {
                    SetOutput(OutputPath[..^oldExt.Length] + value.Extension, markTouched: true);
                }
            }
            else
            {
                UpdateSuggestedOutput();
            }

            Raise(nameof(FormatDescription));
            Raise(nameof(FormatTagline));
            Validate();
        }
    }

    public string FormatDescription => SelectedFormat.Description;
    public string FormatTagline => SelectedFormat.Id switch
    {
        "7z" => "LZMA2 solid archive",
        "zip" => "Deflate · Zip64",
        "tar" => "POSIX · uncompressed",
        "tar.gz" => "GZip-compressed TAR",
        "tar.bz2" => "BZip2-compressed TAR",
        "gz" => "Single-file GZip",
        _ => string.Empty
    };

    public int CompressionLevel
    {
        get => _compressionLevel;
        set
        {
            var clamped = Math.Clamp(value, 1, 9);
            if (Set(ref _compressionLevel, clamped))
            {
                Raise(nameof(LevelName));
                Raise(nameof(LevelDescription));
            }
        }
    }

    public string LevelName => LevelNames[Math.Clamp(CompressionLevel, 0, 9)];

    public string LevelDescription
    {
        get
        {
            if (SelectedFormat.Id == "tar")
            {
                return "TAR stores files without compression, so the level has no effect.";
            }

            var quality = CompressionLevel switch
            {
                1 => "Favors speed over size.",
                2 or 3 => "Quick, light compression.",
                4 => "Slightly faster than Balanced.",
                5 => "A balanced trade-off between speed and size.",
                6 => "A little smaller, a little slower.",
                7 => "Strong compression for archival.",
                8 => "Very strong — noticeably slower.",
                _ => "Maximum compression. Expect the slowest speed."
            };
            return $"Level {CompressionLevel} of 9 — {quality}";
        }
    }

    public string OutputPath
    {
        get => _outputPath;
        set
        {
            if (Set(ref _outputPath, value ?? string.Empty))
            {
                if (!_updatingOutput)
                {
                    _outputTouched = true;
                }
                Validate();
            }
        }
    }

    public string ValidationMessage
    {
        get => _validationMessage;
        private set
        {
            if (Set(ref _validationMessage, value))
            {
                Raise(nameof(HasValidationMessage));
                Raise(nameof(CanCreate));
                (CreateCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    public string SourceSummary
    {
        get => _sourceSummary;
        private set => Set(ref _sourceSummary, value);
    }

    public bool HasSources => Sources.Count > 0;
    public bool HasValidationMessage => !string.IsNullOrWhiteSpace(ValidationMessage);
    public bool CanCreate => Sources.Count > 0 && string.IsNullOrEmpty(ValidationMessage);

    public ICommand AddFilesCommand { get; }
    public ICommand AddFolderCommand { get; }
    public ICommand RemoveSourceCommand { get; }
    public ICommand ClearSourcesCommand { get; }
    public ICommand BrowseOutputCommand { get; }
    public ICommand CreateCommand { get; }

    public void AddSources(IEnumerable<string> paths)
    {
        var added = false;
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
                continue;
            }

            var isDirectory = Directory.Exists(fullPath);
            var isFile = File.Exists(fullPath);
            if (!isDirectory && !isFile)
            {
                continue;
            }

            if (Sources.Any(s => string.Equals(s.Path, fullPath, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (isDirectory)
            {
                var trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                Sources.Add(new SourceItem
                {
                    Path = fullPath,
                    Name = Path.GetFileName(trimmed),
                    Detail = "Folder",
                    IsDirectory = true
                });
            }
            else
            {
                var info = new FileInfo(fullPath);
                Sources.Add(new SourceItem
                {
                    Path = fullPath,
                    Name = info.Name,
                    Detail = PowerPlan.FormatBytes(info.Length),
                    IsDirectory = false
                });
            }

            added = true;
        }

        if (added)
        {
            UpdateSuggestedOutput();
            OnSourcesChanged();
        }
    }

    public void RefreshDefaults()
    {
        Raise(nameof(LevelDescription));
    }

    private void AddFiles()
    {
        var files = DialogHelpers.PickFiles("Add files to archive");
        if (files.Length > 0)
        {
            AddSources(files);
        }
    }

    private void AddFolder()
    {
        var folders = DialogHelpers.PickFolders("Add folder to archive");
        if (folders.Length > 0)
        {
            AddSources(folders);
        }
    }

    private void RemoveSource(SourceItem item)
    {
        Sources.Remove(item);
        UpdateSuggestedOutput();
        OnSourcesChanged();
    }

    private void ClearSources()
    {
        Sources.Clear();
        _outputTouched = false;
        UpdateSuggestedOutput();
        OnSourcesChanged();
    }

    private void BrowseOutput()
    {
        var suggested = string.IsNullOrWhiteSpace(OutputPath)
            ? SuggestedFileName()
            : Path.GetFileName(OutputPath);
        var picked = DialogHelpers.PickSaveArchive(suggested, SelectedFormat.Extension, SelectedFormat.Name);
        if (picked is not null)
        {
            SetOutput(picked, markTouched: true);
            Validate();
        }
    }

    private void OnSourcesChanged()
    {
        Raise(nameof(HasSources));
        SourceSummary = Sources.Count == 0
            ? "No sources yet"
            : $"{Sources.Count} {(Sources.Count == 1 ? "source" : "sources")}";
        Validate();
    }

    private void SetOutput(string value, bool markTouched)
    {
        _updatingOutput = true;
        try
        {
            OutputPath = value;
        }
        finally
        {
            _updatingOutput = false;
        }

        if (markTouched)
        {
            _outputTouched = true;
        }
    }

    private void UpdateSuggestedOutput()
    {
        if (Sources.Count == 0)
        {
            _outputTouched = false;
            SetOutput(string.Empty, markTouched: false);
            return;
        }

        if (_outputTouched)
        {
            return;
        }

        var first = Sources[0];
        string baseName;
        string directory;
        if (Sources.Count == 1)
        {
            if (first.IsDirectory)
            {
                var trimmed = first.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                baseName = Path.GetFileName(trimmed);
                directory = Path.GetDirectoryName(trimmed) ?? string.Empty;
            }
            else
            {
                baseName = Path.GetFileNameWithoutExtension(first.Path);
                directory = Path.GetDirectoryName(first.Path) ?? string.Empty;
            }
        }
        else
        {
            baseName = "Archive-" + DateTime.Now.ToString("yyyyMMdd-HHmm");
            directory = first.IsDirectory
                ? Path.GetDirectoryName(first.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? string.Empty
                : Path.GetDirectoryName(first.Path) ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "Archive";
        }

        SetOutput(Path.Combine(directory, baseName + SelectedFormat.Extension), markTouched: false);
    }

    private string SuggestedFileName()
    {
        if (!string.IsNullOrWhiteSpace(OutputPath))
        {
            return Path.GetFileName(OutputPath);
        }

        if (Sources.Count == 1)
        {
            var name = Sources[0].IsDirectory
                ? Sources[0].Name
                : Path.GetFileNameWithoutExtension(Sources[0].Name);
            return name + SelectedFormat.Extension;
        }

        return "Archive" + SelectedFormat.Extension;
    }

    private void Validate()
    {
        string? message = null;
        if (Sources.Count == 0)
        {
            message = null; // The empty state explains what to do; Create stays disabled.
        }
        else if (SelectedFormat.Id == "gz" && (Sources.Count != 1 || Sources[0].IsDirectory))
        {
            message = "GZip stores exactly one file. Pick a single file, or switch to TAR.GZ for folders and multiple files.";
        }
        else if (string.IsNullOrWhiteSpace(OutputPath))
        {
            message = "Choose where to save the archive.";
        }
        else
        {
            string fullOutput;
            try
            {
                fullOutput = Path.GetFullPath(OutputPath);
            }
            catch
            {
                message = "The output path isn't valid.";
                fullOutput = string.Empty;
            }

            if (message is null)
            {
                if (Directory.Exists(fullOutput))
                {
                    message = "That output path is a folder. Add a file name and extension.";
                }
                else if (string.IsNullOrWhiteSpace(Path.GetFileName(fullOutput)))
                {
                    message = "Add a file name for the archive.";
                }
                else if (Sources.Any(s => !s.IsDirectory && string.Equals(s.Path, fullOutput, StringComparison.OrdinalIgnoreCase)))
                {
                    message = "The archive can't overwrite one of its own source files.";
                }
                else if (Sources.Any(s => s.IsDirectory && IsInsideDirectory(fullOutput, s.Path)))
                {
                    message = "The archive can't be saved inside a folder it is archiving.";
                }
            }
        }

        ValidationMessage = message ?? string.Empty;
    }

    private static bool IsInsideDirectory(string candidate, string directory)
    {
        var dir = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(candidate).StartsWith(dir, StringComparison.OrdinalIgnoreCase);
    }

    private void Create()
    {
        Validate();
        if (!CanCreate)
        {
            return;
        }

        var fullOutput = Path.GetFullPath(OutputPath);
        var settings = AppServices.Settings;
        var format = SelectedFormat;
        var detail = $"{Sources.Count} {(Sources.Count == 1 ? "source" : "sources")} · {format.Name} · level {CompressionLevel} · {LevelName}";
        var mode = PowerDrawDialog.Prompt(
            System.Windows.Application.Current?.MainWindow,
            $"Create {Path.GetFileName(fullOutput)}",
            detail,
            JobKind.Create,
            settings);
        if (mode is null)
        {
            return;
        }

        var request = new WorkerRequest
        {
            Operation = WorkerOperation.Create,
            Sources = Sources.Select(s => s.Path).ToList(),
            OutputPath = fullOutput,
            FormatId = format.Id,
            CompressionLevel = CompressionLevel,
            PowerMode = mode.Value.ToString(),
            BufferSizeKb = settings.BufferSizeKb,
            PreserveFileTime = settings.PreserveTimestamps
        };

        var outputDirectory = Path.GetDirectoryName(fullOutput) ?? string.Empty;
        AppServices.Jobs.Enqueue(request, $"Create {Path.GetFileName(fullOutput)}", outputDirectory, mode.Value);
        settings.RememberRecent(settings.RecentLocations, outputDirectory);
        AppServices.SaveSettings();
        _main.ShowToast("Compression queued", $"{Path.GetFileName(fullOutput)} · {mode.Value}", "IconArchive");
        _main.Navigate(NavPage.Queue);
    }
}
