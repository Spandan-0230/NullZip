using System.IO;
using System.Text.Json;
using NullZip.Core.Power;

namespace NullZip.App.Services;

public sealed class AppSettings
{
    public string DefaultPowerMode { get; set; } = nameof(PowerMode.Balanced);
    public bool RememberPowerChoice { get; set; }
    public string? RememberedPowerMode { get; set; }
    public bool ReducedMotion { get; set; }
    public string DefaultFormat { get; set; } = "7z";
    public int DefaultCompressionLevel { get; set; } = 5;
    public int BufferSizeKb { get; set; } = 256;
    public bool PreserveTimestamps { get; set; } = true;
    public bool OverwriteExisting { get; set; } = true;
    public bool ToastsEnabled { get; set; } = true;
    public bool MinimizeToTray { get; set; }
    public bool AutomaticUpdates { get; set; } = true;
    public List<string> Favorites { get; set; } = [];
    public List<string> RecentArchives { get; set; } = [];
    public List<string> RecentLocations { get; set; } = [];
    public List<string> ChecksumAlgorithms { get; set; } = [];

    public PowerMode ResolveDefaultPowerMode()
    {
        if (RememberPowerChoice && !string.IsNullOrWhiteSpace(RememberedPowerMode))
        {
            return PowerPlanner.Parse(RememberedPowerMode);
        }
        return PowerPlanner.Parse(DefaultPowerMode);
    }

    public void RememberRecent(List<string> list, string path, int max = 10)
    {
        list.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        list.Insert(0, path);
        if (list.Count > max)
        {
            list.RemoveRange(max, list.Count - max);
        }
    }
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public static string DirectoryPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NullZip");

    public static string FilePath { get; } = Path.Combine(DirectoryPath, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, Options);
                if (loaded is not null)
                {
                    return loaded;
                }
            }
        }
        catch
        {
            // A corrupt or unreadable settings file must never stop the app from starting.
        }

        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            System.IO.Directory.CreateDirectory(DirectoryPath);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, Options));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch
        {
            // Settings persistence is best-effort.
        }
    }
}
