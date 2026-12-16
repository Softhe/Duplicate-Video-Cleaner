using System.Text.Json;
using System.Security.Cryptography;
using System.Text;

namespace DuplicateVideoCleaner;

// Dark is the default, including for settings files written before themes existed.
internal enum ThemePreference { Dark, Light, System }

internal sealed record AppSettings
{
    internal const int MaxRecentFolders = 5;
    public int SchemaVersion { get; init; } = 1;
    public string LastFolder { get; init; } = string.Empty;
    public int ThresholdSeconds { get; init; } = 60;
    public KeepMode KeepMode { get; init; } = KeepMode.Oldest;
    public bool IncludeSubfolders { get; init; }
    public bool ProtectUndatedClips { get; init; }
    // Strict windows and conservative selection are the defaults, also for settings files
    // written by 1.2.0 and earlier (which grouped by neighbour and ticked every suggestion).
    public GroupingMode Grouping { get; init; } = GroupingMode.Strict;
    public AutoSelection AutoSelection { get; init; } = AutoSelection.Conservative;
    public bool VerifyContent { get; init; }
    public bool PermanentDeletion { get; init; }
    public int WindowX { get; init; } = -1;
    public int WindowY { get; init; } = -1;
    public int WindowWidth { get; init; } = 1160;
    public int WindowHeight { get; init; } = 740;
    public bool Maximized { get; init; }
    public ThemePreference Theme { get; init; } = ThemePreference.Dark;
    public bool ShowThumbnails { get; init; } = true;
    public string[] RecentFolders { get; init; } = [];

    // Most recent first, without duplicates (case-insensitive), capped.
    internal AppSettings WithRecentFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return this;
        var trimmed = folder.Trim();
        return this with
        {
            RecentFolders = RecentFolders.Prepend(trimmed)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxRecentFolders).ToArray()
        };
    }
}

internal sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    internal string SettingsPath { get; }

    internal SettingsService(string? settingsPath = null)
    {
        SettingsPath = settingsPath ?? Environment.GetEnvironmentVariable("DVC_SETTINGS_PATH") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DuplicateVideoCleaner", "settings.json");
    }

    internal AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return new AppSettings();
            using var stream = new FileStream(SettingsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var settings = JsonSerializer.Deserialize<AppSettings>(stream, JsonOptions);
            return Validate(settings ?? new AppSettings());
        }
        catch
        {
            return new AppSettings();
        }
    }

    internal void Save(AppSettings settings)
    {
        settings = Validate(settings);
        var directory = Path.GetDirectoryName(SettingsPath)!;
        Directory.CreateDirectory(directory);
        var temporary = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var pathKey = Path.GetFullPath(SettingsPath).ToUpperInvariant();
        var mutexName = "Local\\DuplicateVideoCleaner.Settings." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pathKey)));
        using var mutex = new Mutex(false, mutexName);
        var acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new IOException("Settings are busy in another application instance. Try again.");
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings, JsonOptions));
            File.Move(temporary, SettingsPath, true);
        }
        finally
        {
            try { File.Delete(temporary); } catch { }
            if (acquired) mutex.ReleaseMutex();
        }
    }

    internal static AppSettings Validate(AppSettings settings) => settings with
    {
        SchemaVersion = 1,
        LastFolder = settings.LastFolder ?? string.Empty,
        ThresholdSeconds = Math.Clamp(settings.ThresholdSeconds, 1, 86400),
        KeepMode = Enum.IsDefined(settings.KeepMode) ? settings.KeepMode : KeepMode.Oldest,
        Grouping = Enum.IsDefined(settings.Grouping) ? settings.Grouping : GroupingMode.Strict,
        AutoSelection = Enum.IsDefined(settings.AutoSelection) ? settings.AutoSelection : AutoSelection.Conservative,
        WindowWidth = Math.Clamp(settings.WindowWidth, 920, 7680),
        WindowHeight = Math.Clamp(settings.WindowHeight, 600, 4320),
        Theme = Enum.IsDefined(settings.Theme) ? settings.Theme : ThemePreference.Dark,
        RecentFolders = (settings.RecentFolders ?? []).Where(folder => !string.IsNullOrWhiteSpace(folder))
            .Select(folder => folder.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(AppSettings.MaxRecentFolders).ToArray()
    };
}
