using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using NullZip.App.Infrastructure;
using NullZip.App.Services;
using NullZip.App.Views;
using NullZip.Core.Integration;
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

public sealed class VolumeOption
{
    public required string Label { get; init; }
    public long Bytes { get; init; }
    public override string ToString() => Label;
}

public sealed class CreateViewModel : ObservableObject
{
    private static readonly string[] LevelNames =
    [
        "Store", "Fastest", "Very fast", "Fast", "Quick", "Balanced", "Good", "Strong", "Very strong", "Maximum"
    ];

    private static readonly VolumeOption[] VolumeOptionList =
    [
        new() { Label = "Single file", Bytes = 0 },
        new() { Label = "16 MB · volumes", Bytes = 16L * 1024 * 1024 },
        new() { Label = "32 MB · volumes", Bytes = 32L * 1024 * 1024 },
        new() { Label = "64 MB · volumes", Bytes = 64L * 1024 * 1024 },
        new() { Label = "128 MB · volumes", Bytes = 128L * 1024 * 1024 },
        new() { Label = "256 MB · volumes", Bytes = 256L * 1024 * 1024 },
        new() { Label = "512 MB · volumes", Bytes = 512L * 1024 * 1024 },
        new() { Label = "1 GB · volumes", Bytes = 1024L * 1024 * 1024 },
        new() { Label = "2 GB · volumes", Bytes = 2L * 1024 * 1024 * 1024 },
        new() { Label = "4 GB · volumes", Bytes = 4L * 1024 * 1024 * 1024 }
    ];

    private readonly MainViewModel _main;
    private ArchiveFormatOption _selectedFormat;
    private int _compressionLevel;
    private string _outputPath = string.Empty;
    private bool _outputTouched;
    private bool _updatingOutput;
    private string _validationMessage = string.Empty;
    private string _sourceSummary = "No sources yet";
    private string _password = string.Empty;
    private bool _encryptHeaders;
    private bool _solid = true;
    private bool _createSfx;
    private bool _emailAfter;
    private VolumeOption _selectedVolumeOption = VolumeOptionList[0];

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

            if (!Is7zSelected)
            {
                if (_createSfx)
                {
                    _createSfx = false;
                    Raise(nameof(CreateSfx));
                }
                if (_encryptHeaders)
                {
                    _encryptHeaders = false;
                    Raise(nameof(EncryptHeaders));
                }
            }

            if (_outputTouched && !string.IsNullOrWhiteSpace(OutputPath))
            {
                var replaced = ReplaceKnownExtension(OutputPath, EffectiveExtension);
                if (replaced is not null)
                {
                    SetOutput(replaced, markTouched: true);
                }
            }
            else
            {
                UpdateSuggestedOutput();
            }

            Raise(nameof(Is7zSelected));
            Raise(nameof(IsSfxActive));
            Raise(nameof(HasPassword));
            Raise(nameof(CanUseHeaderEncryption));
            Raise(nameof(OptionsSummary));
            Raise(nameof(OutputHint));
            Raise(nameof(FormatDescription));
            Raise(nameof(FormatTagline));
            Validate();
        }
    }

    public string FormatDescription => SelectedFormat.Description;
    public string FormatTagline => SelectedFormat.Id switch
    {
        "7z" => "LZMA · AES-256 · SFX",
        "zip" => "Deflate · Zip64",
        "tar" => "POSIX · uncompressed",
        "tar.gz" => "GZip-compressed TAR",
        "tar.bz2" => "BZip2-compressed TAR",
        "tar.zst" => "Zstandard-compressed TAR",
        "tar.lz" => "LZip-compressed TAR",
        "gz" => "Single-file GZip",
        "bz2" => "Single-file BZip2",
        "zst" => "Single-file Zstandard",
        "lz" => "Single-file LZip",
        _ => string.Empty
    };

    public bool Is7zSelected => string.Equals(SelectedFormat.Id, "7z", StringComparison.OrdinalIgnoreCase);
    public bool IsSfxActive => Is7zSelected && CreateSfx;
    public bool HasPassword => !string.IsNullOrEmpty(_password);
    public bool CanUseHeaderEncryption => Is7zSelected && HasPassword;

    public string Password
    {
        get => _password;
        set
        {
            var next = value ?? string.Empty;
            if (!Set(ref _password, next))
            {
                return;
            }

            if (next.Length == 0 && _encryptHeaders)
            {
                _encryptHeaders = false;
                Raise(nameof(EncryptHeaders));
            }
            Raise(nameof(HasPassword));
            Raise(nameof(CanUseHeaderEncryption));
            Raise(nameof(OptionsSummary));
            Validate();
        }
    }

    public bool EncryptHeaders
    {
        get => _encryptHeaders;
        set
        {
            var next = value && CanUseHeaderEncryption;
            if (Set(ref _encryptHeaders, next))
            {
                Raise(nameof(OptionsSummary));
            }
        }
    }

    public bool Solid
    {
        get => _solid;
        set
        {
            if (Set(ref _solid, value))
            {
                Raise(nameof(OptionsSummary));
            }
        }
    }

    public bool CreateSfx
    {
        get => _createSfx;
        set
        {
            if (!Is7zSelected || !Set(ref _createSfx, value))
            {
                return;
            }

            if (_outputTouched && !string.IsNullOrWhiteSpace(OutputPath))
            {
                if (value && OutputPath.EndsWith(".7z", StringComparison.OrdinalIgnoreCase))
                {
                    SetOutput(OutputPath[..^3] + ".exe", markTouched: true);
                }
                else if (!value && OutputPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    SetOutput(OutputPath[..^4] + ".7z", markTouched: true);
                }
            }
            else
            {
                UpdateSuggestedOutput();
            }

            Raise(nameof(IsSfxActive));
            Raise(nameof(OptionsSummary));
            Raise(nameof(OutputHint));
            Validate();
        }
    }

    /// <summary>
    /// Opens the default mail client with the finished archive attached once the create job succeeds.
    /// </summary>
    public bool EmailAfter
    {
        get => _emailAfter;
        set => Set(ref _emailAfter, value);
    }

    public IReadOnlyList<VolumeOption> VolumeOptions => VolumeOptionList;

    public VolumeOption SelectedVolumeOption
    {
        get => _selectedVolumeOption;
        set
        {
            if (value is null || !Set(ref _selectedVolumeOption, value))
            {
                return;
            }

            Raise(nameof(OptionsSummary));
            Raise(nameof(OutputHint));
            Validate();
        }
    }

    public string OptionsSummary
    {
        get
        {
            if (!Is7zSelected)
            {
                return string.Empty;
            }

            var parts = new List<string> { Solid ? "Solid" : "Non-solid" };
            if (HasPassword)
            {
                parts.Add(EncryptHeaders ? "AES-256 + encrypted names" : "AES-256");
            }
            else
            {
                parts.Add("No encryption");
            }
            if (SelectedVolumeOption.Bytes > 0)
            {
                parts.Add(SelectedVolumeOption.Label.Replace(" · volumes", " volumes"));
            }
            if (CreateSfx)
            {
                parts.Add("Self-extracting");
            }
            return string.Join(" · ", parts);
        }
    }

    public string OutputHint
    {
        get
        {
            if (Is7zSelected && SelectedVolumeOption.Bytes > 0)
            {
                return IsSfxActive
                    ? "The .exe stub and its volumes are saved together: name.exe plus name.7z.001, .002… Old extra parts are removed."
                    : "Volumes are saved as name.7z.001, .002… beside the archive. Old extra parts are removed.";
            }
            if (IsSfxActive)
            {
                return "Built as a self-extracting .exe and moved into place only when it finishes. A failed job leaves nothing behind.";
            }
            return "Built as a temporary file and moved into place only when it finishes. A failed job leaves nothing behind.";
        }
    }

    private string EffectiveExtension => IsSfxActive ? ".exe" : SelectedFormat.Extension;

    private string? ReplaceKnownExtension(string path, string newExtension)
    {
        var known = Formats
            .Select(f => f.Extension)
            .Append(".exe")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(e => e.Length);
        foreach (var extension in known)
        {
            if (path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                return path[..^extension.Length] + newExtension;
            }
        }
        return null;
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
            if (SelectedFormat.Id is "bz2" or "tar.bz2" or "lz" or "tar.lz")
            {
                return "This codec balances its block size automatically; the level slider is stored for consistency but has little effect.";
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

    /// <summary>
    /// Resets the form to the default create state and prefills the supplied Explorer selection.
    /// </summary>
    public void PrepareForShell(IReadOnlyList<string> paths, bool emailAfter)
    {
        Sources.Clear();
        _outputTouched = false;
        SetOutput(string.Empty, markTouched: false);

        var settings = AppServices.Settings;
        var format = ArchiveFormatCatalog.Creatable.FirstOrDefault(f =>
            string.Equals(f.Id, settings.DefaultFormat, StringComparison.OrdinalIgnoreCase))
            ?? ArchiveFormatCatalog.Creatable[0];
        if (!ReferenceEquals(_selectedFormat, format))
        {
            SelectedFormat = format;
        }

        Password = string.Empty;
        EncryptHeaders = false;
        Solid = true;
        CreateSfx = false;
        SelectedVolumeOption = VolumeOptionList[0];
        CompressionLevel = Math.Clamp(settings.DefaultCompressionLevel, 1, 9);
        EmailAfter = emailAfter;

        AddSources(paths);
        if (Sources.Count == 0)
        {
            UpdateSuggestedOutput();
            OnSourcesChanged();
        }
        else
        {
            // Refresh the summary/validation after the format and output settle on the new sources.
            Validate();
            Raise(nameof(EmailAfter));
        }
    }

    /// <summary>
    /// Runs the Explorer "Add to …7z/.zip" quick action: confirms replacement, asks for Power Draw,
    /// and queues the archive beside the selected item.
    /// </summary>
    public void QuickCompressFromShell(IReadOnlyList<string> paths, string formatId, bool emailAfter)
    {
        if (paths.Count == 0)
        {
            return;
        }

        var format = Formats.FirstOrDefault(f => string.Equals(f.Id, formatId, StringComparison.OrdinalIgnoreCase));
        if (format is null)
        {
            return;
        }

        string fullOutput;
        try
        {
            fullOutput = ArchiveNaming.GetQuickArchivePath(paths, format.Id, p => Directory.Exists(p));
        }
        catch
        {
            return;
        }

        if (paths.Any(p =>
                !Directory.Exists(p) &&
                string.Equals(Path.GetFullPath(p), fullOutput, StringComparison.OrdinalIgnoreCase)))
        {
            _main.ShowToast("Archive not created", "The archive would overwrite one of its source files.", "IconInfo");
            return;
        }

        if (paths.Any(p => Directory.Exists(p) && IsInsideDirectory(fullOutput, p)))
        {
            _main.ShowToast("Archive not created", "The archive can't be saved inside a folder it is archiving.", "IconInfo");
            return;
        }

        if (File.Exists(fullOutput))
        {
            var owner = Application.Current?.MainWindow;
            var question = $"\"{Path.GetFileName(fullOutput)}\" already exists in this folder.\n\nReplace it?";
            var choice = owner is not null && owner.IsVisible
                ? MessageBox.Show(owner, question, "NullZip", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                : MessageBox.Show(question, "NullZip", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (choice != MessageBoxResult.Yes)
            {
                return;
            }
        }

        var settings = AppServices.Settings;
        var level = Math.Clamp(settings.DefaultCompressionLevel, 1, 9);
        var detail = $"{paths.Count} {(paths.Count == 1 ? "source" : "sources")} · {format.Name} · level {level} · {LevelNames[level]}";
        var jobTitle = $"Create {Path.GetFileName(fullOutput)}";
        var mode = PowerDrawDialog.Prompt(
            Application.Current?.MainWindow,
            jobTitle,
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
            Sources = paths.ToList(),
            OutputPath = fullOutput,
            FormatId = format.Id,
            CompressionLevel = level,
            Solid = true,
            PowerMode = mode.Value.ToString(),
            BufferSizeKb = settings.BufferSizeKb,
            PreserveFileTime = settings.PreserveTimestamps
        };

        var outputDirectory = Path.GetDirectoryName(fullOutput) ?? string.Empty;
        var job = AppServices.Jobs.Enqueue(request, jobTitle, outputDirectory, mode.Value);
        if (emailAfter)
        {
            _main.TrackEmailAfterJob(job);
        }

        settings.RememberRecent(settings.RecentLocations, outputDirectory);
        AppServices.SaveSettings();
        _main.ShowToast(
            "Compression queued",
            $"{Path.GetFileName(fullOutput)} · {mode.Value}" + (emailAfter ? " · email when done" : string.Empty),
            "IconArchive");
        _main.Navigate(NavPage.Queue);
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
        var picked = DialogHelpers.PickSaveArchive(
            suggested,
            EffectiveExtension,
            IsSfxActive ? "7z self-extracting" : SelectedFormat.Name);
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
        var firstPath = first.IsDirectory
            ? first.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : first.Path;
        var directory = Path.GetDirectoryName(firstPath) ?? string.Empty;
        var baseName = ArchiveNaming.GetArchiveBaseName(
            Sources.Select(s => s.Path).ToList(),
            p => Directory.Exists(p));
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "Archive";
        }

        SetOutput(Path.Combine(directory, baseName + EffectiveExtension), markTouched: false);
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
            return name + EffectiveExtension;
        }

        return "Archive" + EffectiveExtension;
    }

    private void Validate()
    {
        string? message = null;
        if (Sources.Count == 0)
        {
            message = null; // The empty state explains what to do; Create stays disabled.
        }
        else if ((SelectedFormat.Id is "gz" or "bz2" or "zst" or "lz") && (Sources.Count != 1 || Sources[0].IsDirectory))
        {
            var companion = SelectedFormat.Id switch
            {
                "bz2" => "TAR.BZ2",
                "zst" => "TAR.ZST",
                "lz" => "TAR.LZ",
                _ => "TAR.GZ"
            };
            message = $"{SelectedFormat.Name} stores exactly one file. Pick a single file, or switch to {companion} for folders and multiple files.";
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
                else if (IsSfxActive && !fullOutput.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    message = "Self-extracting archives use an .exe file name.";
                }
                else if (Is7zSelected && EncryptHeaders && !HasPassword)
                {
                    message = "Enter a password to encrypt file names and headers.";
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
        if (Is7zSelected)
        {
            detail += $" · {OptionsSummary}";
        }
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
            Password = Is7zSelected && HasPassword ? Password : null,
            EncryptHeaders = Is7zSelected && HasPassword && EncryptHeaders,
            Solid = !Is7zSelected || Solid,
            VolumeSizeBytes = Is7zSelected ? SelectedVolumeOption.Bytes : 0,
            CreateSfx = IsSfxActive,
            PowerMode = mode.Value.ToString(),
            BufferSizeKb = settings.BufferSizeKb,
            PreserveFileTime = settings.PreserveTimestamps
        };

        var outputDirectory = Path.GetDirectoryName(fullOutput) ?? string.Empty;
        var job = AppServices.Jobs.Enqueue(request, $"Create {Path.GetFileName(fullOutput)}", outputDirectory, mode.Value);
        if (EmailAfter)
        {
            _main.TrackEmailAfterJob(job);
        }
        settings.RememberRecent(settings.RecentLocations, outputDirectory);
        AppServices.SaveSettings();
        _main.ShowToast(
            "Compression queued",
            $"{Path.GetFileName(fullOutput)} · {mode.Value}" + (EmailAfter ? " · email when done" : string.Empty),
            "IconArchive");
        _main.Navigate(NavPage.Queue);
    }
}
