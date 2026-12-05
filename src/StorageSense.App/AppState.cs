using System.IO;
using System.Windows;
using StorageSense.Core;

namespace StorageSense.App;

public sealed class DashboardData
{
    public IReadOnlyList<DriveSummary> Drives { get; init; } = Array.Empty<DriveSummary>();
    public IReadOnlyList<CategoryStat> Categories { get; init; } = Array.Empty<CategoryStat>();
    public IReadOnlyList<FileEntry> LargestFiles { get; init; } = Array.Empty<FileEntry>();
    public IReadOnlyList<DirectoryRow> LargestDirectories { get; init; } = Array.Empty<DirectoryRow>();
    public IReadOnlyList<FileEntry> RecentFiles { get; init; } = Array.Empty<FileEntry>();
    public long TotalCapacity { get; init; }
    public long TotalFree { get; init; }
    public long IndexedFiles { get; init; }
    public long IndexedBytes { get; init; }
    public long RecoveredBytes { get; init; }
    public long IndexedDirectories { get; init; }
    public int IndexedRoots { get; init; }
    public int RecoveryPending { get; init; }
    public DateTime? LastScannedUtc { get; init; }
    public long TotalUsed => Math.Max(0, TotalCapacity - TotalFree);
    public double TotalUsedFraction => TotalCapacity <= 0 ? 0 : (double)TotalUsed / TotalCapacity;
}

/// <summary>
/// Process-wide service container. The UI is code-behind driven; this holds the
/// expensive services and the settings singleton so every page shares one state.
/// </summary>
public sealed class AppState : IDisposable
{
    private static readonly Lazy<AppState> Lazy = new(() => new AppState());
    public static AppState Current => Lazy.Value;

    private readonly object _settingsGate = new();
    private CancellationTokenSource? _scanCts;
    private bool _initialized;

    private AppState()
    {
        SettingsStore = new SettingsStore();
        Settings = AppSettings.CreateDefault();
        Database = new IndexDatabase();
        Scanner = new StorageScanner(Database);
        Duplicates = new DuplicateFinder(Database);
        ArchiveScanner = new ArchiveScanner();
        ArchiveListings = new ArchiveListingService();
        ArchiveInspector = new ArchiveInspector();
        InstalledApps = new InstalledAppsService();
        Recovery = new RecoveryService(Database, () => Settings);
        Tools = new ToolPaths();

        Recovery.ToastRequested += message => Notify(message);
        Recovery.RecordChanged += record => RecoveryChanged?.Invoke(record);
        Recovery.CatalogChanged += () => RecoveryCatalogChanged?.Invoke();
    }

    public SettingsStore SettingsStore { get; }
    public AppSettings Settings { get; private set; }
    public IndexDatabase Database { get; }
    public StorageScanner Scanner { get; }
    public DuplicateFinder Duplicates { get; }
    public ArchiveScanner ArchiveScanner { get; }
    public ArchiveListingService ArchiveListings { get; }
    public ArchiveInspector ArchiveInspector { get; }
    public InstalledAppsService InstalledApps { get; }
    public RecoveryService Recovery { get; }
    public ToolPaths Tools { get; private set; }

    public bool IsScanning { get; private set; }
    public bool IsRecoveryRunning => Recovery.IsRunning;
    public string RecoveryStatus => Recovery.Status;
    public bool IsUnlocked { get; private set; }
    public bool IsElevated { get; private set; }
    public bool HasPassword => SecurityManager.HasPassword();

    public event Action? UnlockChanged;
    public event Action? ElevationChanged;

    public event Action<string>? ToastRequested;
    public event Action<string>? NavigateRequested;
    public event Action? DashboardChanged;
    public event Action<ScanProgress>? ScanProgressChanged;
    public event Action? ScanningChanged;
    public event Action? ToolsChanged;
    public event Action<RecoveryRecord>? RecoveryChanged;
    public event Action? RecoveryCatalogChanged;

    public void Initialize()
    {
        if (_initialized) return;
        _initialized = true;
        AppPaths.EnsureCreated();
        Settings = SettingsStore.Load();
        Settings.EnsureDefaults();
        ThemeManager.Apply(Settings.Theme);
    }

    public void StartRecoveryIfEnabled()
    {
        if (Settings.RecoveryEnabled && !Recovery.IsRunning) Recovery.Start();
    }

    public bool Unlock(string password)
    {
        if (!SecurityManager.VerifyPassword(password)) return false;
        IsUnlocked = true;
        AppStateUnlock.IsUnlocked = true;
        UnlockChanged?.Invoke();
        return true;
    }

    public void SetPassword(string password)
    {
        SecurityManager.SetPassword(password);
        IsUnlocked = true;
        AppStateUnlock.IsUnlocked = true;
        UnlockChanged?.Invoke();
    }

    public void Lock()
    {
        if (!HasPassword) return;
        IsUnlocked = false;
        AppStateUnlock.IsUnlocked = false;
        DisableElevation();
        UnlockChanged?.Invoke();
    }

    /// <summary>
    /// Drops every protected-path check in Core until the app locks or exits.
    /// The caller is responsible for the confirmation and the password re-entry.
    /// </summary>
    public void EnableElevation()
    {
        if (IsElevated) return;
        IsElevated = true;
        AppStateUnlock.IsElevated = true;
        ElevationChanged?.Invoke();
    }

    public void DisableElevation()
    {
        if (!IsElevated) return;
        IsElevated = false;
        AppStateUnlock.IsElevated = false;
        ElevationChanged?.Invoke();
    }

    public async Task StartAsync()
    {
        try
        {
            var detected = await Task.Run(() => ToolLocator.Detect(Settings.WinRarPath)).ConfigureAwait(true);
            Tools = detected;
            ToolsChanged?.Invoke();
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warn("Archive tools could not be detected.", ex.Message);
        }

        if (Settings.ScanOnStartup)
        {
            try
            {
                await RunScanAsync(null, CancellationToken.None).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                AppLogger.Instance.Warn("Startup scan failed.", ex.Message);
            }
        }
    }

    public void SaveSettings()
    {
        lock (_settingsGate)
        {
            Settings.EnsureDefaults();
            SettingsStore.Save(Settings);
        }
    }

    public void ApplyRecoverySettings()
    {
        SaveSettings();
        if (Settings.RecoveryEnabled)
        {
            if (!Recovery.IsRunning) Recovery.Start();
            else Recovery.ApplySettings();
        }
        else if (Recovery.IsRunning)
        {
            _ = Recovery.StopAsync();
        }
        ScanningChanged?.Invoke();
    }

    public async Task<ToolPaths> RefreshToolsAsync()
    {
        var detected = await Task.Run(() => ToolLocator.Detect(Settings.WinRarPath)).ConfigureAwait(true);
        Tools = detected;
        ToolsChanged?.Invoke();
        return detected;
    }

    public void SetTheme(string theme)
    {
        Settings.Theme = string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
        ThemeManager.Apply(Settings.Theme);
        SaveSettings();
    }

    public void Notify(string message)
    {
        var app = Application.Current;
        if (app?.Dispatcher is null) return;
        if (app.Dispatcher.CheckAccess()) ToastRequested?.Invoke(message);
        else app.Dispatcher.BeginInvoke(() => ToastRequested?.Invoke(message));
    }

    public void NavigateTo(string page)
    {
        var app = Application.Current;
        if (app?.Dispatcher is null) return;
        if (app.Dispatcher.CheckAccess()) NavigateRequested?.Invoke(page);
        else app.Dispatcher.BeginInvoke(() => NavigateRequested?.Invoke(page));
    }

    public IReadOnlyList<DriveSummary> GetDrives()
    {
        var result = new List<DriveSummary>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady) continue;
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                result.Add(new DriveSummary(
                    drive.Name,
                    string.IsNullOrWhiteSpace(drive.VolumeLabel) ? "" : drive.VolumeLabel,
                    drive.DriveFormat,
                    drive.DriveType,
                    drive.TotalSize,
                    drive.AvailableFreeSpace,
                    true));
            }
            catch
            {
                // A drive can disappear between enumeration and inspection.
            }
        }
        return result
            .OrderByDescending(d => d.DriveType == DriveType.Fixed)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public Task<DashboardData> LoadDashboardAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var drives = GetDrives();
            var roots = Database.GetRoots();
            var records = Database.GetRecoveryRecords(500);
            return new DashboardData
            {
                Drives = drives,
                Categories = Database.GetCategoryTotals(),
                LargestFiles = Database.GetLargestFiles(12),
                LargestDirectories = Database.GetLargestDirectories(10),
                RecentFiles = Database.GetRecentFiles(10),
                TotalCapacity = drives.Sum(d => d.TotalBytes),
                TotalFree = drives.Sum(d => d.FreeBytes),
                IndexedFiles = roots.Sum(r => r.Files),
                IndexedDirectories = roots.Sum(r => r.Directories),
                IndexedBytes = roots.Sum(r => r.Bytes),
                IndexedRoots = roots.Count,
                RecoveredBytes = Database.GetTotalRecoveredBytes(),
                RecoveryPending = records.Count(r => r.StateValue == RecoveryState.AwaitingConfirmation),
                LastScannedUtc = roots.Count == 0 ? null : roots.Max(r => r.ScannedUtc)
            };
        }, ct);
    }

    public async Task<ScanResult?> RunScanAsync(IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        lock (_settingsGate)
        {
            if (IsScanning) return null;
            IsScanning = true;
        }
        ScanningChanged?.Invoke();

        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _scanCts = linked;
        try
        {
            var roots = Settings.ScanRoots.Count > 0
                ? Settings.ScanRoots
                : StorageScanner.NormalizeRoots(PathPolicy.DriveRoots());
            var options = new ScanOptions
            {
                Roots = roots,
                IncludeSystemFolders = Settings.IncludeSystemFolders,
                FollowReparsePoints = Settings.FollowReparsePoints,
                ExcludedFolderNames = new HashSet<string>(Settings.ExcludedFolders, StringComparer.OrdinalIgnoreCase)
            };
            var relay = progress is null
                ? null
                : new Progress<ScanProgress>(p =>
                {
                    progress.Report(p);
                    ScanProgressChanged?.Invoke(p);
                });
            var result = await Scanner.ScanAsync(options, relay, linked.Token).ConfigureAwait(true);
            AppLogger.Instance.Info("Index scan finished",
                $"{result.Files:N0} files, {Format.Bytes(result.Bytes)}, {result.Errors:N0} inaccessible entries");
            DashboardChanged?.Invoke();
            return result;
        }
        catch (OperationCanceledException)
        {
            Notify("Scan cancelled. The previous index is unchanged.");
            return null;
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error("Index scan failed.", ex.Message);
            Notify("Scan failed: " + ex.Message);
            return null;
        }
        finally
        {
            lock (_settingsGate)
            {
                IsScanning = false;
            }
            _scanCts = null;
            linked.Dispose();
            ScanningChanged?.Invoke();
        }
    }

    public void CancelScan()
    {
        try { _scanCts?.Cancel(); } catch { }
    }

    public string ShortScanRoots()
    {
        var roots = Settings.ScanRoots.Count > 0 ? Settings.ScanRoots : PathPolicy.DriveRoots().ToList();
        return roots.Count == 0 ? "No roots selected" : string.Join("  ·  ", roots.Select(r => r.TrimEnd('\\')));
    }

    public void Dispose()
    {
        try { _scanCts?.Cancel(); } catch { }
        try { Recovery.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3)); } catch { }
        try { Database.Dispose(); } catch { }
    }
}

public static class ThemeManager
{
    public static string CurrentTheme { get; private set; } = "dark";

    public static void Apply(string theme)
    {
        var app = Application.Current;
        if (app is null) return;
        CurrentTheme = string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
        var source = new Uri(
            CurrentTheme == "light" ? "Themes/Light.xaml" : "Themes/Dark.xaml",
            UriKind.Relative);
        var dictionary = new ResourceDictionary { Source = source };
        if (app.Resources.MergedDictionaries.Count == 0)
            app.Resources.MergedDictionaries.Add(dictionary);
        else
            app.Resources.MergedDictionaries[0] = dictionary;
        app.Resources["App.Theme"] = CurrentTheme;
    }
}
