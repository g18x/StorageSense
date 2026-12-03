using System.Text.Json;
using System.Text.Json.Serialization;

namespace StorageSense.Core;

public sealed class AppSettings
{
    public string Theme { get; set; } = "dark";
    public bool RecoveryEnabled { get; set; }
    public string RecoveryMode { get; set; } = nameof(Core.RecoveryMode.Confirmation);
    public List<string> MonitoredFolders { get; set; } = new();
    public List<string> MonitoredExtensions { get; set; } = new()
    {
        ".zip", ".rar", ".7z", ".tar", ".gz", ".bz2", ".xz", ".tgz", ".cab"
    };
    public bool NotificationsEnabled { get; set; } = true;
    public bool UseRecycleBin { get; set; } = true;
    public bool AllowSizeOnlyAutoDelete { get; set; }
    public bool OnlyObservedExtractions { get; set; }
    public bool SequentialExtractionEnabled { get; set; }
    public int SettleSeconds { get; set; } = 8;
    public int MinArchiveSizeMb { get; set; } = 1;
    public bool ScanOnStartup { get; set; }
    public List<string> ScanRoots { get; set; } = new();
    public bool IncludeSystemFolders { get; set; } = true;
    public bool FollowReparsePoints { get; set; }
    public string? WinRarPath { get; set; }
    public int DuplicateMinSizeMb { get; set; } = 1;
    public List<string> ExcludedFolders { get; set; } = new()
    {
        "$Recycle.Bin", "System Volume Information", "node_modules", ".git"
    };
    public bool FirstRunCompleted { get; set; }

    [JsonIgnore]
    public RecoveryMode RecoveryModeValue =>
        Enum.TryParse<RecoveryMode>(RecoveryMode, true, out var mode) ? mode : Core.RecoveryMode.Confirmation;

    public static AppSettings CreateDefault()
    {
        var s = new AppSettings();
        s.EnsureDefaults();
        return s;
    }

    public void EnsureDefaults()
    {
        MonitoredFolders ??= new();
        MonitoredExtensions ??= new();
        ScanRoots ??= new();
        ExcludedFolders ??= new();
        if (MonitoredFolders.Count == 0)
        {
            var downloads = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (Directory.Exists(downloads)) MonitoredFolders.Add(downloads);
        }
        MonitoredFolders = MonitoredFolders
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(PathPolicy.Normalize)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        MonitoredExtensions = MonitoredExtensions
            .Where(e => e.StartsWith('.'))
            .Select(e => e.ToLowerInvariant())
            .Distinct()
            .ToList();
        if (MonitoredExtensions.Count == 0)
        {
            MonitoredExtensions = new() { ".zip", ".rar", ".7z", ".tar", ".gz", ".bz2", ".xz", ".tgz", ".cab" };
        }
        if (ScanRoots.Count == 0)
        {
            ScanRoots = PathPolicy.DriveRoots(readyOnly: true)
                .Where(r => new DriveInfo(r).DriveType == DriveType.Fixed)
                .ToList();
        }
        else
        {
            ScanRoots = ScanRoots.Select(PathPolicy.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        if (SettleSeconds < 3) SettleSeconds = 3;
        if (SettleSeconds > 120) SettleSeconds = 120;
        if (MinArchiveSizeMb < 0) MinArchiveSizeMb = 0;
        if (DuplicateMinSizeMb < 0) DuplicateMinSizeMb = 0;
    }
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _path;

    public SettingsStore(string? path = null)
    {
        _path = path ?? AppPaths.SettingsPath;
    }

    public AppSettings Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var json = File.ReadAllText(_path);
                var settings = JsonSerializer.Deserialize<AppSettings>(json, Options);
                if (settings is not null)
                {
                    settings.EnsureDefaults();
                    return settings;
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warn("Could not read settings; using defaults.", ex.Message);
        }
        var defaults = AppSettings.CreateDefault();
        Save(defaults);
        return defaults;
    }

    public void Save(AppSettings settings)
    {
        try
        {
            AppPaths.EnsureCreated();
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Options));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error("Could not save settings.", ex.Message);
        }
    }
}
