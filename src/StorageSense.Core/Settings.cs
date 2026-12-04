using System.Text.Json;
using System.Text.Json.Serialization;

namespace StorageSense.Core;

public sealed class AppSettings
{
    public string Theme { get; set; } = "dark";
    public bool RecoveryEnabled { get; set; }
    public string RecoveryMode { get; set; } = nameof(Core.RecoveryMode.Confirmation);
    public List<string> MonitoredFolders { get; set; } = new();

    /// <summary>
    /// Default scope is the whole machine: every ready fixed drive. When this is
    /// true, recovery looks only at <see cref="MonitoredFolders"/> instead.
    /// </summary>
    public bool MonitorSelectedFoldersOnly { get; set; }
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

    /// <summary>
    /// Roots discovery walks. Every ready fixed drive by default; the explicit
    /// folder list when the scope is narrowed.
    /// </summary>
    public IReadOnlyList<string> EffectiveScanRoots()
    {
        if (MonitorSelectedFoldersOnly)
        {
            return MonitoredFolders
                .Where(Directory.Exists)
                .Select(PathPolicy.Normalize)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        var drives = PathPolicy.DriveRoots(readyOnly: true)
            .Where(root =>
            {
                try { return new DriveInfo(root).DriveType == DriveType.Fixed; }
                catch { return false; }
            })
            .Select(PathPolicy.Normalize)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return drives.Count > 0
            ? drives
            : MonitoredFolders
                .Where(Directory.Exists)
                .Select(PathPolicy.Normalize)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
    }

    /// <summary>
    /// Folders the filesystem watchers attach to, with the depth each one uses.
    /// Drive roots are watched one level deep: a recursive watcher on a whole
    /// volume overflows its change buffer within seconds and turns every event
    /// into a full rescan. Deep watchers cover the folders people extract into;
    /// the periodic catalog sweep covers everything else.
    /// </summary>
    public IReadOnlyList<WatchRoot> EffectiveWatchRoots()
    {
        var roots = new List<WatchRoot>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string path, bool recursive)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var normalized = PathPolicy.Normalize(path);
            if (normalized.Length == 0 || !Directory.Exists(normalized)) return;
            if (!seen.Add(normalized + (recursive ? "|deep" : "|shallow"))) return;
            roots.Add(new WatchRoot(normalized, recursive));
        }

        if (MonitorSelectedFoldersOnly)
        {
            foreach (var folder in MonitoredFolders) Add(folder, true);
            return roots;
        }

        foreach (var drive in EffectiveScanRoots()) Add(drive, false);
        foreach (var folder in CommonContentFolders()) Add(folder, true);
        return roots;
    }

    private static IEnumerable<string> CommonContentFolders()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return Path.Combine(profile, "Downloads");
        yield return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
    }
}

public readonly record struct WatchRoot(string Path, bool Recursive);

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
