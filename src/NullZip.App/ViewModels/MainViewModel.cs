using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NullZip.App.Infrastructure;
using NullZip.App.Services;
using NullZip.App.Views;
using NullZip.Core.Cli;
using NullZip.Core.Engine;
using NullZip.Core.Integration;
using NullZip.Core.Models;
using NullZip.Core.Power;
using NullZip.Core.Worker;

namespace NullZip.App.ViewModels;

public enum NavPage
{
    Home,
    Create,
    Browse,
    Benchmark,
    Tools,
    Queue,
    Settings
}

public sealed class PaletteCommand
{
    public required string Title { get; init; }
    public string Subtitle { get; init; } = string.Empty;
    public string Group { get; init; } = string.Empty;
    public string Keywords { get; init; } = string.Empty;
    public Geometry? Icon { get; init; }
    public required Action Action { get; init; }
    public string SearchBlob => $"{Title} {Subtitle} {Group} {Keywords}".ToLowerInvariant();
}

public sealed class MainViewModel : ObservableObject
{
    private readonly DispatcherTimer _toastTimer;
    private object _currentPage;
    private NavPage _currentSection = NavPage.Home;
    private bool _isPaletteOpen;
    private string _paletteQuery = string.Empty;
    private PaletteCommand? _selectedPaletteCommand;
    private bool _isToastVisible;
    private string _toastTitle = string.Empty;
    private string _toastMessage = string.Empty;
    private string _toastGlyphKey = "IconCheck";

    private JobItem? _watchedJob;
    private bool _hasActiveJob;
    private bool _hasQueueBadge;
    private int _queueBadgeCount;
    private string _sidebarJobTitle = "Engine ready";
    private string _sidebarJobSubtitle = "Idle · waiting for work";
    private double _sidebarPercent;
    private string _sidebarPercentText = string.Empty;
    private bool _sidebarPaused;
    private bool _sidebarAnimating;

    private List<PaletteCommand> _allPaletteCommands = [];
    private readonly ICommand _dismissToastCommand;
    private readonly HashSet<Guid> _emailAfterJobs = [];

    public MainViewModel()
    {
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            IsToastVisible = false;
        };

        _dismissToastCommand = new RelayCommand(() =>
        {
            _toastTimer.Stop();
            IsToastVisible = false;
        });

        Home = new HomeViewModel(this);
        Create = new CreateViewModel(this);
        Browse = new BrowseViewModel(this);
        Benchmark = new BenchmarkViewModel(this);
        Tools = new ToolsViewModel(this);
        Queue = new QueueViewModel(this);
        SettingsVm = new SettingsViewModel(this);
        Updater = new AppUpdater(this);

        _currentPage = Home;

        AppServices.Jobs.StateChanged += OnJobsStateChanged;
        AppServices.Jobs.JobFinished += OnJobFinished;
        AppServices.SettingsChanged += OnSettingsChanged;

        RefreshJobStatus();
    }

    public AppSettings Settings => AppServices.Settings;
    public JobManager Jobs => AppServices.Jobs;

    public HomeViewModel Home { get; }
    public CreateViewModel Create { get; }
    public BrowseViewModel Browse { get; }
    public BenchmarkViewModel Benchmark { get; }
    public ToolsViewModel Tools { get; }
    public QueueViewModel Queue { get; }
    public SettingsViewModel SettingsVm { get; }
    public AppUpdater Updater { get; }

    /// <summary>Starts background checks that should not run before the main window exists.</summary>
    public void StartBackgroundServices()
    {
        Updater.StartAutomatic();
    }

    public event Action? NavigationChanged;
    public event Action? PaletteOpened;

    /// <summary>Raised after an in-app toast is shown so the window can mirror it to the system tray when in the background.</summary>
    public event Action<string, string>? ToastRaised;

    /// <summary>Raised when a job reaches a terminal state so the window can mirror it on the taskbar.</summary>
    public event Action<JobStatus>? TerminalJobState;

    public object CurrentPage
    {
        get => _currentPage;
        private set => Set(ref _currentPage, value);
    }

    public NavPage CurrentSection
    {
        get => _currentSection;
        private set => Set(ref _currentSection, value);
    }

    public bool MotionEnabled => !Settings.ReducedMotion && SystemParameters.ClientAreaAnimation;

    // ----- Sidebar status -----
    public bool HasActiveJob { get => _hasActiveJob; private set => Set(ref _hasActiveJob, value); }
    public bool HasQueueBadge { get => _hasQueueBadge; private set => Set(ref _hasQueueBadge, value); }
    public int QueueBadgeCount { get => _queueBadgeCount; private set => Set(ref _queueBadgeCount, value); }
    public string SidebarJobTitle { get => _sidebarJobTitle; private set => Set(ref _sidebarJobTitle, value); }
    public string SidebarJobSubtitle { get => _sidebarJobSubtitle; private set => Set(ref _sidebarJobSubtitle, value); }
    public double SidebarPercent { get => _sidebarPercent; private set => Set(ref _sidebarPercent, value); }
    public string SidebarPercentText { get => _sidebarPercentText; private set => Set(ref _sidebarPercentText, value); }
    public bool SidebarPaused { get => _sidebarPaused; private set => Set(ref _sidebarPaused, value); }
    public bool SidebarAnimating { get => _sidebarAnimating; private set => Set(ref _sidebarAnimating, value); }

    // ----- Toast -----
    public bool IsToastVisible { get => _isToastVisible; private set => Set(ref _isToastVisible, value); }
    public string ToastTitle { get => _toastTitle; private set => Set(ref _toastTitle, value); }
    public string ToastMessage { get => _toastMessage; private set => Set(ref _toastMessage, value); }
    public string ToastGlyphKey { get => _toastGlyphKey; private set { if (Set(ref _toastGlyphKey, value)) Raise(nameof(ToastGlyph)); } }
    public Geometry? ToastGlyph => TryFindGeometry(ToastGlyphKey);

    // ----- Command palette -----
    public bool IsPaletteOpen
    {
        get => _isPaletteOpen;
        private set => Set(ref _isPaletteOpen, value);
    }

    public string PaletteQuery
    {
        get => _paletteQuery;
        set
        {
            if (Set(ref _paletteQuery, value ?? string.Empty))
            {
                ApplyPaletteFilter();
            }
        }
    }

    public ObservableCollection<PaletteCommand> FilteredCommands { get; } = [];

    public bool HasPaletteResults => FilteredCommands.Count > 0;

    public PaletteCommand? SelectedPaletteCommand
    {
        get => _selectedPaletteCommand;
        set => Set(ref _selectedPaletteCommand, value);
    }

    public ICommand DismissToastCommand => _dismissToastCommand;

    public ICommand OpenPaletteCommand => new RelayCommand(OpenPalette);
    public ICommand ClosePaletteCommand => new RelayCommand(ClosePalette);

    public void Navigate(NavPage page)
    {
        var target = GetPage(page);
        CurrentSection = page;
        if (!ReferenceEquals(CurrentPage, target))
        {
            CurrentPage = target;
        }

        if (page == NavPage.Home)
        {
            Home.Refresh();
        }
        else if (page == NavPage.Settings)
        {
            SettingsVm.Refresh();
        }
        else if (page == NavPage.Queue)
        {
            Queue.Refresh();
        }

        Raise(nameof(CurrentSection));
        NavigationChanged?.Invoke();
    }

    public void NavigateHome() => Navigate(NavPage.Home);

    public async Task OpenArchiveInBrowseAsync(string path)
    {
        Navigate(NavPage.Browse);
        await Browse.OpenArchiveAsync(path);
    }

    public void ShowToast(string title, string message, string glyphKey = "IconCheck")
    {
        if (!Settings.ToastsEnabled)
        {
            return;
        }

        ToastTitle = title;
        ToastMessage = message;
        ToastGlyphKey = glyphKey;
        IsToastVisible = true;
        _toastTimer.Stop();
        _toastTimer.Start();
        ToastRaised?.Invoke(title, message);
    }

    // ----- Launch arguments, tray actions -----

    /// <summary>Routes arguments from a first launch, Explorer verbs, or a forwarded second launch.</summary>
    public void HandleCommandLineArgs(IReadOnlyList<string> args)
    {
        var command = LaunchArguments.ParseInteraction(args);
        switch (command.Action)
        {
            case LaunchAction.Open:
            {
                var path = ResolveExistingPaths(command.Paths).FirstOrDefault(File.Exists);
                if (path is not null)
                {
                    _ = OpenArchiveInBrowseAsync(path);
                }
                break;
            }
            case LaunchAction.Extract:
            case LaunchAction.ExtractHere:
            case LaunchAction.ExtractTo:
            {
                var paths = ResolveExistingPaths(command.Paths).Where(File.Exists).ToList();
                if (paths.Count == 0)
                {
                    break;
                }

                var plans = ShellExtractionPlanner.Create(command.Action, paths);
                if (plans.Count > 0)
                {
                    _ = ExtractFromShellAsync(plans);
                }
                break;
            }
            case LaunchAction.QuickCompress:
            {
                var paths = ResolveExistingPaths(command.Paths);
                if (paths.Count > 0 && !string.IsNullOrWhiteSpace(command.Option))
                {
                    Create.QuickCompressFromShell(paths, command.Option, command.EmailAfter);
                }
                break;
            }
            case LaunchAction.Checksum:
            {
                var paths = ResolveExistingPaths(command.Paths);
                Navigate(NavPage.Tools);
                if (paths.Count > 0)
                {
                    _ = RunChecksumFromShellAsync(paths, command.Option);
                }
                break;
            }
            case LaunchAction.Compress:
            {
                var paths = ResolveExistingPaths(command.Paths);
                Navigate(NavPage.Create);
                Create.PrepareForShell(paths, command.EmailAfter);
                break;
            }
            case LaunchAction.Tools:
            {
                var paths = ResolveExistingPaths(command.Paths);
                Navigate(NavPage.Tools);
                if (paths.Count > 0)
                {
                    Tools.AddPaths(paths);
                }
                break;
            }
            case LaunchAction.Auto:
            {
                var paths = ResolveExistingPaths(command.Paths);
                if (paths.Count == 0)
                {
                    break;
                }

                if (paths.Count == 1 && File.Exists(paths[0]) && ArchiveFormatCatalog.IsSupportedArchiveExtension(paths[0]))
                {
                    _ = OpenArchiveInBrowseAsync(paths[0]);
                }
                else
                {
                    Navigate(NavPage.Create);
                    Create.AddSources(paths);
                }
                break;
            }
        }
    }

    public JobItem? ActiveJob => AppServices.Jobs.Jobs.FirstOrDefault(j => j.IsActive);

    public void PauseOrResumeActiveJob()
    {
        var job = ActiveJob;
        if (job is null)
        {
            return;
        }

        if (job.CanPause)
        {
            AppServices.Jobs.Pause(job);
        }
        else if (job.CanResume)
        {
            AppServices.Jobs.Resume(job);
        }
    }

    public void CancelActiveJob()
    {
        var job = ActiveJob;
        if (job is not null)
        {
            AppServices.Jobs.Cancel(job);
        }
    }

    /// <summary>
    /// Runs an Explorer extraction directly against the queue. Archives are never loaded into
    /// Browse; only a metadata-only encryption probe runs so encrypted archives can ask for a
    /// password before the job starts. Multiple archives share one destination for Extract files,
    /// use each archive's folder for Extract Here, and get separate sibling folders for Extract to.
    /// </summary>
    private async Task ExtractFromShellAsync(IReadOnlyList<ShellExtractionPlan> plans)
    {
        try
        {
            if (plans.Count == 0)
            {
                return;
            }

            string? sharedDestination = null;
            if (plans.Any(p => p.NeedsDestinationPrompt))
            {
                sharedDestination = DialogHelpers.PickFolder(
                    "Choose where to extract",
                    Path.GetDirectoryName(plans[0].ArchivePath));
                if (string.IsNullOrWhiteSpace(sharedDestination))
                {
                    return;
                }
            }

            var targets = new List<(ShellExtractionPlan Plan, string Destination)>(plans.Count);
            foreach (var plan in plans)
            {
                var destination = plan.NeedsDestinationPrompt ? sharedDestination : plan.TargetFolder;
                if (string.IsNullOrWhiteSpace(destination))
                {
                    ShowToast("Extraction failed", "Choose a folder to extract into.", "IconInfo");
                    return;
                }

                targets.Add((plan, destination));
            }

            var passwords = new List<string?>(targets.Count);
            foreach (var target in targets)
            {
                var archiveName = Path.GetFileName(target.Plan.ArchivePath);
                var (cancelled, password) = await ResolveShellExtractionPasswordAsync(target.Plan.ArchivePath, archiveName);
                if (cancelled)
                {
                    return;
                }

                passwords.Add(password);
            }

            var settings = AppServices.Settings;
            var owner = Application.Current?.MainWindow;
            var modes = new PowerMode[targets.Count];
            var sharedPowerDraw = true;
            if (targets.Count == 1)
            {
                var mode = PowerDrawDialog.Prompt(
                    owner,
                    $"Extract {Path.GetFileName(targets[0].Plan.ArchivePath)}",
                    $"All entries  →  {targets[0].Destination}",
                    JobKind.Extract,
                    settings);
                if (mode is null)
                {
                    return;
                }

                modes[0] = mode.Value;
            }
            else
            {
                var firstChoice = PowerDrawDialog.PromptBatch(
                    owner,
                    $"Extract {targets.Count} archives",
                    BuildBatchDetail(targets),
                    JobKind.Extract,
                    settings,
                    targets.Count);
                if (firstChoice is null)
                {
                    return;
                }

                sharedPowerDraw = firstChoice.ApplyToAll;
                modes[0] = firstChoice.Mode;
                if (sharedPowerDraw)
                {
                    for (var i = 1; i < targets.Count; i++)
                    {
                        modes[i] = firstChoice.Mode;
                    }
                }
                else
                {
                    for (var i = 1; i < targets.Count; i++)
                    {
                        var mode = PowerDrawDialog.Prompt(
                            owner,
                            $"Extract {Path.GetFileName(targets[i].Plan.ArchivePath)} ({i + 1} of {targets.Count})",
                            $"All entries  →  {targets[i].Destination}",
                            JobKind.Extract,
                            settings);
                        if (mode is null)
                        {
                            return;
                        }

                        modes[i] = mode.Value;
                    }
                }
            }

            for (var i = 0; i < targets.Count; i++)
            {
                var (plan, destination) = targets[i];
                var archiveName = Path.GetFileName(plan.ArchivePath);
                var request = new WorkerRequest
                {
                    Operation = WorkerOperation.Extract,
                    InputPath = plan.ArchivePath,
                    OutputPath = destination,
                    Password = passwords[i],
                    Overwrite = settings.OverwriteExisting,
                    PreserveFileTime = settings.PreserveTimestamps,
                    PowerMode = modes[i].ToString(),
                    BufferSizeKb = settings.BufferSizeKb
                };

                AppServices.Jobs.Enqueue(request, $"Extract {archiveName}", destination, modes[i]);
                settings.RememberRecent(settings.RecentLocations, destination);
            }

            AppServices.SaveSettings();
            if (targets.Count == 1)
            {
                ShowToast("Extraction queued", $"{Path.GetFileName(targets[0].Plan.ArchivePath)} · {modes[0]}", "IconExtract");
            }
            else
            {
                var powerText = sharedPowerDraw ? $" · {modes[0]}" : " · individual Power Draw";
                ShowToast("Extraction queued", $"{targets.Count} archives{powerText}", "IconExtract");
            }

            Navigate(NavPage.Queue);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowToast("Extraction failed", ArchiveErrorFormatter.Describe(ex), "IconInfo");
        }
    }

    private static string BuildBatchDetail(IReadOnlyList<(ShellExtractionPlan Plan, string Destination)> targets)
    {
        var first = targets[0].Destination;
        var sameDestination = targets.All(t => string.Equals(t.Destination, first, StringComparison.OrdinalIgnoreCase));
        return sameDestination ? $"All entries  →  {first}" : "All entries  →  separate folders";
    }

    private async Task<(bool Cancelled, string? Password)> ResolveShellExtractionPasswordAsync(string archivePath, string archiveName)
    {
        string? password = null;
        var retry = false;
        while (true)
        {
            try
            {
                var encrypted = await AppServices.Engine.IsEncryptedAsync(archivePath, password);
                if (!encrypted || !string.IsNullOrEmpty(password))
                {
                    return (false, password);
                }

                var entered = PasswordDialog.Prompt(Application.Current?.MainWindow, archiveName, retry);
                if (string.IsNullOrEmpty(entered))
                {
                    return (true, null);
                }

                password = entered;
                retry = true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!ArchiveErrorFormatter.IsPasswordRelated(ex))
                {
                    throw;
                }

                var entered = PasswordDialog.Prompt(Application.Current?.MainWindow, archiveName, retry || !string.IsNullOrEmpty(password));
                if (string.IsNullOrEmpty(entered))
                {
                    return (true, null);
                }

                password = entered;
                retry = true;
            }
        }
    }

    /// <summary>Registers a create job so its finished archive opens in the default mail app.</summary>
    public void TrackEmailAfterJob(JobItem job)
    {
        _emailAfterJobs.Add(job.Id);
    }

    private async Task RunChecksumFromShellAsync(IReadOnlyList<string> paths, string? algorithmId)
    {
        try
        {
            await Tools.RunFromShellAsync(paths, algorithmId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowToast("Checksum failed", ex.Message, "IconInfo");
        }
    }

    private async Task ComposeEmailForJobAsync(JobItem job)
    {
        var output = job.OutputPath ?? job.Request.OutputPath;
        var attachments = EmailComposer.ResolveAttachments(output, job.Request.VolumeSizeBytes > 0);
        if (attachments.Count == 0)
        {
            ShowToast("Email not started", "The finished archive could not be found.", "IconInfo");
            return;
        }

        var subject = Path.GetFileName(output) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(subject))
        {
            subject = Path.GetFileName(attachments[0]) ?? string.Empty;
        }

        var ownerHandle = IntPtr.Zero;
        if (Application.Current?.MainWindow is { } window)
        {
            try
            {
                ownerHandle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            }
            catch
            {
                // The compose dialog still opens without an owner handle.
            }
        }

        EmailDraftOutcome outcome;
        try
        {
            outcome = await EmailComposer.ComposeAsync(
                attachments,
                subject,
                ownerHandle,
                Path.GetDirectoryName(output));
        }
        catch
        {
            outcome = EmailDraftOutcome.Failed;
        }

        switch (outcome)
        {
            case EmailDraftOutcome.Composed:
                ShowToast(
                    "Email draft ready",
                    attachments.Count == 1
                        ? subject
                        : $"{subject} + {attachments.Count - 1} more {(attachments.Count == 2 ? "file" : "files")}",
                    "IconCheck");
                break;
            case EmailDraftOutcome.FallbackOpened:
                ShowToast(
                    "Email app opened",
                    $"Attach {Path.GetFileName(attachments[0])} manually before sending.",
                    "IconInfo");
                break;
            case EmailDraftOutcome.Failed:
                ShowToast("Email not started", "No email app could be opened.", "IconInfo");
                break;
        }
    }

    private static List<string> ResolveExistingPaths(IEnumerable<string> rawPaths)
    {
        var result = new List<string>();
        foreach (var raw in rawPaths)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            try
            {
                var full = Path.GetFullPath(raw);
                if (File.Exists(full) || Directory.Exists(full))
                {
                    result.Add(full);
                }
            }
            catch
            {
                // Ignore malformed command-line paths.
            }
        }

        return result;
    }

    public void OpenPalette()
    {
        BuildPaletteCommands();
        PaletteQuery = string.Empty;
        ApplyPaletteFilter();
        IsPaletteOpen = true;
        PaletteOpened?.Invoke();
    }

    public void ClosePalette()
    {
        IsPaletteOpen = false;
        PaletteQuery = string.Empty;
    }

    public void MovePaletteSelection(int delta)
    {
        if (FilteredCommands.Count == 0)
        {
            SelectedPaletteCommand = null;
            return;
        }

        var index = SelectedPaletteCommand is null ? -1 : FilteredCommands.IndexOf(SelectedPaletteCommand);
        index = Math.Clamp(index + delta, 0, FilteredCommands.Count - 1);
        SelectedPaletteCommand = FilteredCommands[index];
    }

    public void ExecutePaletteSelection()
    {
        var command = SelectedPaletteCommand ?? FilteredCommands.FirstOrDefault();
        if (command is null)
        {
            return;
        }

        ClosePalette();
        command.Action();
    }

    private void ApplyPaletteFilter()
    {
        var tokens = PaletteQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var matches = _allPaletteCommands
            .Where(c => tokens.All(t => c.SearchBlob.Contains(t, StringComparison.OrdinalIgnoreCase)))
            .Take(24)
            .ToList();

        FilteredCommands.Clear();
        foreach (var command in matches)
        {
            FilteredCommands.Add(command);
        }

        SelectedPaletteCommand = FilteredCommands.FirstOrDefault();
        Raise(nameof(HasPaletteResults));
    }

    private void BuildPaletteCommands()
    {
        var commands = new List<PaletteCommand>
        {
            new() { Title = "Go to Home", Subtitle = "Dashboard, recents, and quick actions", Group = "Navigate", Icon = FindGeometry("IconHome"), Keywords = "dashboard start", Action = () => Navigate(NavPage.Home) },
            new() { Title = "Create archive", Subtitle = "Compress files and folders", Group = "Navigate", Icon = FindGeometry("IconArchive"), Keywords = "compress zip 7z new", Action = () => Navigate(NavPage.Create) },
            new() { Title = "Browse archive", Subtitle = "Inspect and extract archive contents", Group = "Navigate", Icon = FindGeometry("IconFolderOpen"), Keywords = "open zip 7z rar extract", Action = () => Navigate(NavPage.Browse) },
            new() { Title = "Open benchmark", Subtitle = "Compare compression ratio against encode and decode speed", Group = "Navigate", Icon = FindGeometry("IconBolt"), Keywords = "benchmark speed performance measure throughput ratio codec", Action = () => Navigate(NavPage.Benchmark) },
            new() { Title = "Open tools", Subtitle = "Compute checksums and verify file integrity", Group = "Navigate", Icon = FindGeometry("IconTools"), Keywords = "checksum hash verify sha256 sha512 sha384 sha1 blake3 blake2sp crc32 crc64 xxh64 integrity", Action = () => Navigate(NavPage.Tools) },
            new() { Title = "Open job queue", Subtitle = "Monitor, pause, resume, or cancel jobs", Group = "Navigate", Icon = FindGeometry("IconQueue"), Keywords = "jobs progress", Action = () => Navigate(NavPage.Queue) },
            new() { Title = "Open settings", Subtitle = "Power Draw, defaults, motion, and privacy", Group = "Navigate", Icon = FindGeometry("IconSettings"), Keywords = "preferences options", Action = () => Navigate(NavPage.Settings) },
            new() { Title = "Open archive…", Subtitle = "Choose an archive to inspect", Group = "Actions", Icon = FindGeometry("IconFolderOpen"), Keywords = "file picker browse", Action = () => Home.OpenArchiveCommand.Execute(null) },
            new() { Title = "Extract archive…", Subtitle = "Pick an archive and destination folder", Group = "Actions", Icon = FindGeometry("IconExtract"), Keywords = "unzip unpack", Action = () => Home.ExtractArchiveCommand.Execute(null) },
            new() { Title = "Add files to a new archive…", Subtitle = "Start a compression job", Group = "Actions", Icon = FindGeometry("IconPlus"), Keywords = "compress new", Action = () => { Navigate(NavPage.Create); Create.AddFilesCommand.Execute(null); } },
            new() { Title = "Add folder to a new archive…", Subtitle = "Start a compression job from a folder", Group = "Actions", Icon = FindGeometry("IconFolder"), Keywords = "compress directory", Action = () => { Navigate(NavPage.Create); Create.AddFolderCommand.Execute(null); } },
            new() { Title = "Clear finished jobs", Subtitle = "Remove completed, failed, and cancelled jobs from the queue", Group = "Actions", Icon = FindGeometry("IconTrash"), Keywords = "clean queue", Action = () => AppServices.Jobs.ClearFinished() },
            new() { Title = "Exit NullZip", Subtitle = "Close the window and stop the worker engine", Group = "Actions", Icon = FindGeometry("IconClose"), Keywords = "quit close shutdown", Action = () => Application.Current?.Shutdown() },
            new() { Title = Settings.ReducedMotion ? "Enable animations" : "Reduce motion", Subtitle = "Toggle sheen and page transition animations", Group = "Actions", Icon = FindGeometry("IconBolt"), Keywords = "accessibility animation", Action = () =>
                {
                    Settings.ReducedMotion = !Settings.ReducedMotion;
                    AppServices.SaveSettings();
                    ShowToast(Settings.ReducedMotion ? "Reduced motion on" : "Reduced motion off", "Animations updated", "IconCheck");
                } },
            new() { Title = "Open settings folder", Subtitle = SettingsStore.DirectoryPath, Group = "Actions", Icon = FindGeometry("IconSettings"), Keywords = "appdata config", Action = () => SettingsVm.OpenSettingsFolder() },
            new() { Title = "Check for updates", Subtitle = "Look for a newer NullZip release on GitHub", Group = "Actions", Icon = FindGeometry("IconBolt"), Keywords = "upgrade version github release update", Action = () => Updater.CheckNowCommand.Execute(null) }
        };

        foreach (var recent in Settings.RecentArchives.Where(File.Exists).Take(6))
        {
            var path = recent;
            commands.Add(new PaletteCommand
            {
                Title = "Open " + Path.GetFileName(path),
                Subtitle = Path.GetDirectoryName(path) ?? string.Empty,
                Group = "Recent",
                Icon = FindGeometry("IconClock"),
                Keywords = "recent history " + path,
                Action = () => _ = OpenArchiveInBrowseAsync(path)
            });
        }

        foreach (var favorite in Settings.Favorites.Where(File.Exists).Take(6))
        {
            var path = favorite;
            commands.Add(new PaletteCommand
            {
                Title = "Open pinned " + Path.GetFileName(path),
                Subtitle = Path.GetDirectoryName(path) ?? string.Empty,
                Group = "Favorites",
                Icon = FindGeometry("IconStar"),
                Keywords = "favorite pinned " + path,
                Action = () => _ = OpenArchiveInBrowseAsync(path)
            });
        }

        _allPaletteCommands = commands;
    }

    private object GetPage(NavPage page) => page switch
    {
        NavPage.Home => Home,
        NavPage.Create => Create,
        NavPage.Browse => Browse,
        NavPage.Benchmark => Benchmark,
        NavPage.Tools => Tools,
        NavPage.Queue => Queue,
        NavPage.Settings => SettingsVm,
        _ => Home
    };

    private void OnJobsStateChanged()
    {
        RefreshJobStatus();
        Updater.NotifyJobsChanged();
    }

    private void OnJobFinished(JobItem job)
    {
        var emailAfter = _emailAfterJobs.Remove(job.Id);
        if (job.Status == JobStatus.Completed)
        {
            ShowToast("Job complete", $"{job.Title} · {job.ProgressSummary}", "IconCheck");
        }
        else if (job.Status == JobStatus.Failed)
        {
            ShowToast("Job failed", $"{job.Title} · {job.Message}", "IconInfo");
        }
        else
        {
            ShowToast("Job cancelled", job.Title, "IconInfo");
        }

        TerminalJobState?.Invoke(job.Status);
        if (emailAfter && job.Status == JobStatus.Completed)
        {
            _ = ComposeEmailForJobAsync(job);
        }
    }

    private void OnSettingsChanged()
    {
        Raise(nameof(MotionEnabled));
        if (!Settings.ToastsEnabled)
        {
            _toastTimer.Stop();
            IsToastVisible = false;
        }
        RefreshJobStatus();
    }

    private void RefreshJobStatus()
    {
        var jobs = AppServices.Jobs.Jobs;
        var active = jobs.FirstOrDefault(j => j.IsActive) ?? jobs.FirstOrDefault(j => j.IsQueued);
        if (!ReferenceEquals(_watchedJob, active))
        {
            if (_watchedJob is not null)
            {
                _watchedJob.PropertyChanged -= OnWatchedJobChanged;
            }
            _watchedJob = active;
            if (_watchedJob is not null)
            {
                _watchedJob.PropertyChanged += OnWatchedJobChanged;
            }
        }

        var pending = jobs.Count(j => j.IsActive || j.IsQueued);
        HasQueueBadge = pending > 0;
        QueueBadgeCount = pending;

        HasActiveJob = active is not null;
        if (active is null)
        {
            SidebarJobTitle = "Engine ready";
            SidebarJobSubtitle = "Idle · waiting for work";
            SidebarPercent = 0;
            SidebarPercentText = string.Empty;
            SidebarPaused = false;
            SidebarAnimating = false;
        }
        else
        {
            SidebarJobTitle = active.Title;
            SidebarPaused = active.Status == JobStatus.Paused;
            SidebarPercent = active.Percent;
            SidebarPercentText = active.PercentText;
            SidebarJobSubtitle = active.Status switch
            {
                JobStatus.Queued => "Queued",
                JobStatus.Paused => "Paused",
                _ => string.IsNullOrWhiteSpace(active.Phase) ? "Starting" : active.Phase
            };
            SidebarAnimating = MotionEnabled && active.Status == JobStatus.Running;
        }
    }

    private void OnWatchedJobChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_watchedJob is null)
        {
            return;
        }

        SidebarPercent = _watchedJob.Percent;
        SidebarPercentText = _watchedJob.PercentText;
        SidebarJobSubtitle = _watchedJob.Status switch
        {
            JobStatus.Queued => "Queued",
            JobStatus.Paused => "Paused",
            JobStatus.Running => string.IsNullOrWhiteSpace(_watchedJob.Phase) ? "Starting" : _watchedJob.Phase,
            _ => _watchedJob.StatusLabel
        };
        SidebarPaused = _watchedJob.Status == JobStatus.Paused;
        SidebarAnimating = MotionEnabled && _watchedJob.Status == JobStatus.Running;
    }

    private static Geometry? FindGeometry(string key) => TryFindGeometry(key);

    private static Geometry? TryFindGeometry(string key) =>
        Application.Current?.TryFindResource(key) as Geometry;

    public void Shutdown()
    {
        _toastTimer.Stop();
        Updater.Dispose();
        AppServices.Jobs.Shutdown();
        AppServices.SaveSettings();
    }
}
