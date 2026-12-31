using System.Collections.ObjectModel;
using System.Windows.Input;
using NullZip.App.Infrastructure;
using NullZip.App.Services;
using NullZip.Core.Integration;
using NullZip.Core.Models;
using NullZip.Core.Power;

namespace NullZip.App.ViewModels;

public sealed class PowerOption
{
    public required PowerPlan Plan { get; init; }
    public PowerMode Mode => Plan.Mode;
    public string Display => $"{Plan.Name} — {Plan.CpuPercent}%";
    public string Detail => Plan.Summary;
    public string Tagline => Plan.Tagline;
}

public sealed class BufferOption
{
    public int Kb { get; init; }
    public string Label => Kb >= 1024 ? $"{Kb / 1024} MB" : $"{Kb} KB";
}

public sealed class SettingsViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private string _rememberHint = string.Empty;

    public SettingsViewModel(MainViewModel main)
    {
        _main = main;
        PowerOptions = new ObservableCollection<PowerOption>(PowerPlanner.All().Select(p => new PowerOption { Plan = p }));
        BufferOptions = new ObservableCollection<BufferOption>(new[] { 64, 128, 256, 512, 1024, 2048, 4096 }.Select(k => new BufferOption { Kb = k }));
        OpenSettingsFolderCommand = new RelayCommand(OpenSettingsFolder);
        OpenDefaultAppsCommand = new RelayCommand(() => DialogHelpers.OpenUri("ms-settings:defaultapps"));
        ResetCommand = new RelayCommand(ResetToDefaults);
        Refresh();
    }

    public AppSettings S => AppServices.Settings;

    public ObservableCollection<PowerOption> PowerOptions { get; }
    public ObservableCollection<BufferOption> BufferOptions { get; }
    public IReadOnlyList<ArchiveFormatOption> Formats => ArchiveFormatCatalog.Creatable;

    public PowerOption SelectedPowerOption
    {
        get => PowerOptions.FirstOrDefault(o => o.Mode == PowerPlanner.Parse(S.DefaultPowerMode)) ?? PowerOptions[1];
        set
        {
            if (value is null)
            {
                return;
            }
            S.DefaultPowerMode = value.Mode.ToString();
            AppServices.SaveSettings();
            Raise();
            Raise(nameof(SelectedPowerDetail));
            Raise(nameof(RememberHint));
        }
    }

    public string SelectedPowerDetail => SelectedPowerOption.Detail;
    public bool RememberPowerChoice
    {
        get => S.RememberPowerChoice;
        set
        {
            S.RememberPowerChoice = value;
            if (!value)
            {
                S.RememberedPowerMode = null;
            }
            AppServices.SaveSettings();
            Raise();
            Raise(nameof(RememberHint));
        }
    }

    public string RememberHint
    {
        get => _rememberHint;
        private set => Set(ref _rememberHint, value);
    }

    public bool ReducedMotion
    {
        get => S.ReducedMotion;
        set
        {
            S.ReducedMotion = value;
            AppServices.SaveSettings();
            Raise();
            Raise(nameof(MotionNote));
        }
    }

    public string MotionNote => S.ReducedMotion
        ? "Sheen and page transitions are off. Suited to reduced-motion preferences."
        : "Sheen progress bars and gentle page transitions are enabled.";

    public ArchiveFormatOption DefaultFormat
    {
        get => Formats.FirstOrDefault(f => f.Id == S.DefaultFormat) ?? Formats[0];
        set
        {
            if (value is null) return;
            S.DefaultFormat = value.Id;
            AppServices.SaveSettings();
            Raise();
        }
    }

    public int DefaultCompressionLevel
    {
        get => Math.Clamp(S.DefaultCompressionLevel, 1, 9);
        set
        {
            S.DefaultCompressionLevel = Math.Clamp(value, 1, 9);
            AppServices.SaveSettings();
            Raise();
            Raise(nameof(DefaultCompressionLabel));
        }
    }

    public string DefaultCompressionLabel => $"Level {DefaultCompressionLevel} of 9";

    public BufferOption SelectedBufferOption
    {
        get => BufferOptions.FirstOrDefault(b => b.Kb == S.BufferSizeKb) ?? BufferOptions.First(b => b.Kb == 256);
        set
        {
            if (value is null) return;
            S.BufferSizeKb = value.Kb;
            AppServices.SaveSettings();
            Raise();
        }
    }

    public bool OverwriteExisting
    {
        get => S.OverwriteExisting;
        set
        {
            S.OverwriteExisting = value;
            AppServices.SaveSettings();
            Raise();
        }
    }

    public bool PreserveTimestamps
    {
        get => S.PreserveTimestamps;
        set
        {
            S.PreserveTimestamps = value;
            AppServices.SaveSettings();
            Raise();
        }
    }

    public bool ToastsEnabled
    {
        get => S.ToastsEnabled;
        set
        {
            S.ToastsEnabled = value;
            AppServices.SaveSettings();
            Raise();
        }
    }

    public bool MinimizeToTray
    {
        get => S.MinimizeToTray;
        set
        {
            S.MinimizeToTray = value;
            AppServices.SaveSettings();
            Raise();
        }
    }

    public bool ContextMenusEnabled
    {
        get => ShellIntegration.IsContextMenusInstalled();
        set
        {
            if (value == ShellIntegration.IsContextMenusInstalled())
            {
                return;
            }

            try
            {
                if (value)
                {
                    ShellIntegration.InstallContextMenus();
                    _main.ShowToast("Context menus added", "Right-click files, folders, or archives in Explorer", "IconCheck");
                }
                else
                {
                    ShellIntegration.UninstallContextMenus();
                    _main.ShowToast("Context menus removed", "Explorer verbs were cleared for this Windows user", "IconCheck");
                }
            }
            catch (Exception ex)
            {
                _main.ShowToast(
                    "Context menus unchanged",
                    ex is InvalidOperationException && ex.Message.Contains(ShellDefinitions.ShellExtensionFileName, StringComparison.OrdinalIgnoreCase)
                        ? $"The Explorer handler is missing beside NullZip.exe. Reinstall NullZip to restore {ShellDefinitions.ShellExtensionFileName}."
                        : "Windows blocked the registry update",
                    "IconInfo");
            }

            Raise();
            Raise(nameof(ShellStatusText));
        }
    }

    public bool AssociationsEnabled
    {
        get => ShellIntegration.IsAssociationsInstalled();
        set
        {
            if (value == ShellIntegration.IsAssociationsInstalled())
            {
                return;
            }

            try
            {
                if (value)
                {
                    ShellIntegration.InstallAssociations();
                    _main.ShowToast("Archive associations added", "NullZip is offered for archive files in Open with", "IconCheck");
                }
                else
                {
                    ShellIntegration.UninstallAssociations();
                    _main.ShowToast("Associations removed", "Archive defaults were restored for this Windows user", "IconCheck");
                }
            }
            catch
            {
                _main.ShowToast("Associations unchanged", "Windows blocked the registry update", "IconInfo");
            }

            Raise();
            Raise(nameof(ShellStatusText));
        }
    }

    public string ShellStatusText
    {
        get
        {
            var menus = ContextMenusEnabled ? "Context menus on" : "Context menus off";
            var assoc = AssociationsEnabled ? "Associations on" : "Associations off";
            return $"{menus} · {assoc}";
        }
    }

    public AppUpdater Updater => _main.Updater;

    public bool AutomaticUpdates
    {
        get => S.AutomaticUpdates;
        set
        {
            if (S.AutomaticUpdates == value)
            {
                return;
            }

            S.AutomaticUpdates = value;
            AppServices.SaveSettings();
            Raise();
            _main.Updater.OnAutomaticSettingChanged();
        }
    }

    public string ShellExePath => ShellIntegration.CurrentExePath;
    public string SettingsPath => SettingsStore.FilePath;
    public string VersionText => "NullZip " + (typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.1.0");
    public string LicenseText => "MIT License · Copyright (c) 2026 Spandan Bole";
    public string NoticesText => "Built with SharpCompress (MIT), liblzma 5.8.5 (0BSD), the .NET runtime (MIT), and the Inter typeface (SIL OFL 1.1). CRC-64, XXH64, BLAKE2sp, and BLAKE3 are clean-room implementations from public specifications — see THIRD_PARTY_NOTICES.md.";

    public ICommand OpenSettingsFolderCommand { get; }
    public ICommand OpenDefaultAppsCommand { get; }
    public ICommand ResetCommand { get; }

    public void Refresh()
    {
        UpdateRememberHint();

        foreach (var name in new[]
                 {
                     nameof(SelectedPowerOption), nameof(SelectedPowerDetail), nameof(RememberPowerChoice),
                     nameof(ReducedMotion), nameof(MotionNote), nameof(DefaultFormat), nameof(DefaultCompressionLevel),
                     nameof(DefaultCompressionLabel), nameof(SelectedBufferOption), nameof(OverwriteExisting),
                     nameof(PreserveTimestamps), nameof(ToastsEnabled), nameof(MinimizeToTray),
                     nameof(AutomaticUpdates), nameof(ContextMenusEnabled), nameof(AssociationsEnabled),
                     nameof(ShellStatusText)
                 })
        {
            Raise(nameof(name));
        }
    }

    public void OpenSettingsFolder()
    {
        try
        {
            System.IO.Directory.CreateDirectory(SettingsStore.DirectoryPath);
            DialogHelpers.OpenInExplorer(SettingsStore.DirectoryPath);
        }
        catch
        {
            // Opening Explorer is best-effort.
        }
    }

    private void UpdateRememberHint()
    {
        if (S.RememberPowerChoice && !string.IsNullOrWhiteSpace(S.RememberedPowerMode))
        {
            var plan = PowerPlanner.Create(PowerPlanner.Parse(S.RememberedPowerMode));
            RememberHint = $"The next Power Draw prompt will pre-select {plan.Name} ({plan.CpuPercent}%). The prompt still appears before every job.";
        }
        else if (S.RememberPowerChoice)
        {
            RememberHint = "On. The next prompt where you keep the checkbox ticked will store that choice.";
        }
        else
        {
            RememberHint = "Off. Tick “Remember my choice” inside the Power Draw prompt to pre-select a mode next time.";
        }
    }

    private void ResetToDefaults()
    {
        var confirm = Views.ConfirmDialog.Ask(
            System.Windows.Application.Current?.MainWindow,
            "Reset settings?",
            "Power Draw defaults, format defaults, motion, tray behavior, and library lists return to their original values. Explorer integration stays as it is. Your archives and jobs are not touched.",
            "Reset settings",
            "Keep mine");
        if (!confirm)
        {
            return;
        }

        var fresh = new AppSettings();
        S.DefaultPowerMode = fresh.DefaultPowerMode;
        S.RememberPowerChoice = fresh.RememberPowerChoice;
        S.RememberedPowerMode = fresh.RememberedPowerMode;
        S.ReducedMotion = fresh.ReducedMotion;
        S.DefaultFormat = fresh.DefaultFormat;
        S.DefaultCompressionLevel = fresh.DefaultCompressionLevel;
        S.BufferSizeKb = fresh.BufferSizeKb;
        S.PreserveTimestamps = fresh.PreserveTimestamps;
        S.OverwriteExisting = fresh.OverwriteExisting;
        S.ToastsEnabled = fresh.ToastsEnabled;
        S.MinimizeToTray = fresh.MinimizeToTray;
        S.AutomaticUpdates = fresh.AutomaticUpdates;
        S.Favorites.Clear();
        S.RecentArchives.Clear();
        S.RecentLocations.Clear();
        S.ChecksumAlgorithms = [];
        AppServices.SaveSettings();
        _main.Updater.OnAutomaticSettingChanged();
        _main.Tools.ReloadFromSettings();
        Refresh();
        _main.Home.Refresh();
        _main.ShowToast("Settings reset", "Defaults restored", "IconCheck");
    }
}
