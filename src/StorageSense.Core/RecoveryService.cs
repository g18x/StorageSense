namespace StorageSense.Core;

public sealed class RecoveryService : IAsyncDisposable
{
    private readonly IndexDatabase _database;
    private readonly Func<AppSettings> _settingsAccessor;
    private readonly ArchiveScanner _scanner = new();
    private readonly ArchiveInspector _inspector = new();
    private readonly ArchiveRemovalService _removal = new();
    private readonly ExtractionProcessMonitor _processMonitor = new();
    private readonly Dictionary<string, Tracked> _tracked = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _handledSignatures = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly SemaphoreSlim _removalGate = new(1, 1);
    private readonly object _stateGate = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private DateTime _lastCatalogUtc = DateTime.MinValue;
    private DateTime _lastFsEventUtc = DateTime.MinValue;
    private volatile bool _catalogDirty = true;
    private IReadOnlyList<ExtractorActivity> _activities = Array.Empty<ExtractorActivity>();
    private DateTime _lastActivityQueryUtc = DateTime.MinValue;
    private DateTime _startedUtc = DateTime.MinValue;
    private int _ticks;

    public RecoveryService(IndexDatabase database, Func<AppSettings> settingsAccessor)
    {
        _database = database;
        _settingsAccessor = settingsAccessor;
    }

    public bool IsRunning { get; private set; }
    public string Status { get; private set; } = "Off";
    public int TrackedArchives
    {
        get { lock (_stateGate) return _tracked.Count; }
    }

    public event Action<RecoveryRecord>? RecordChanged;
    public event Action<RecoveryRecord>? ApprovalRequested;
    public event Action<string>? ToastRequested;
    public event Action? CatalogChanged;

    public void ApplySettings()
    {
        if (!IsRunning) return;
        RebuildWatchers();
        _catalogDirty = true;
        var settings = _settingsAccessor();
        AppLogger.Instance.Info("Recovery settings applied",
            settings.MonitorSelectedFoldersOnly
                ? $"Scope: selected folders ({string.Join(", ", settings.MonitoredFolders)})"
                : $"Scope: all local drives ({string.Join(", ", settings.EffectiveScanRoots())})");
    }

    public void Start()
    {
        var settings = _settingsAccessor();
        if (!settings.RecoveryEnabled)
        {
            Status = "Off";
            return;
        }
        if (IsRunning) return;

        _cts = new CancellationTokenSource();
        _catalogDirty = true;
        _lastCatalogUtc = DateTime.MinValue;
        _startedUtc = DateTime.UtcNow;
        RebuildWatchers();
        IsRunning = true;
        Status = "Watching";
        _loopTask = Task.Run(() => LoopAsync(_cts.Token));
        AppLogger.Instance.Info("Automatic Storage Recovery started", settings.RecoveryMode);
        ToastRequested?.Invoke(settings.MonitorSelectedFoldersOnly
            ? "Automatic Storage Recovery is watching your selected folders."
            : "Automatic Storage Recovery is watching every local drive.");
    }

    public async Task StopAsync()
    {
        if (!IsRunning) return;
        IsRunning = false;
        Status = "Off";
        try { _cts?.Cancel(); } catch { }
        if (_loopTask is not null)
        {
            try { await _loopTask.ConfigureAwait(false); } catch { }
            _loopTask = null;
        }
        DisposeWatchers();
        _cts?.Dispose();
        _cts = null;
        _catalogDirty = true;
        _activities = Array.Empty<ExtractorActivity>();
        lock (_stateGate) _tracked.Clear();
        _handledSignatures.Clear();
        AppLogger.Instance.Info("Automatic Storage Recovery stopped");
    }

    public void RequestCatalogRefresh()
    {
        _catalogDirty = true;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await TickAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                AppLogger.Instance.Error("Recovery loop error", ex.ToString());
                Status = "Recovered from an error";
            }
            try { await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
        Status = IsRunning ? "Stopped" : "Off";
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var settings = _settingsAccessor();
        if (!settings.RecoveryEnabled) return;
        _ticks++;

        var now = DateTime.UtcNow;
        var eventQuiet = (now - _lastFsEventUtc).TotalSeconds >= 2.0;
        // A whole-machine sweep enumerates every drive, so filesystem events
        // shorten the wait for the next sweep rather than triggering one per
        // file change. The periodic ceiling keeps a full pass bounded.
        var eventCooldown = settings.MonitorSelectedFoldersOnly ? 2 : 90;
        var periodicSeconds = settings.MonitorSelectedFoldersOnly ? 45 : 180;
        var refreshDue = (_catalogDirty && eventQuiet &&
                          (now - _lastCatalogUtc).TotalSeconds >= eventCooldown) ||
                         (now - _lastCatalogUtc).TotalSeconds >= periodicSeconds;
        if (refreshDue)
        {
            await RefreshCatalogAsync(settings, ct).ConfigureAwait(false);
            _catalogDirty = false;
            _lastCatalogUtc = DateTime.UtcNow;
        }

        if ((now - _lastActivityQueryUtc).TotalSeconds >= 5)
        {
            _lastActivityQueryUtc = now;
            try
            {
                _activities = await Task.Run(() => _processMonitor.GetActivities(), ct)
                    .WaitAsync(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppLogger.Instance.Warn("Could not query extraction processes.", ex.Message);
                _activities = Array.Empty<ExtractorActivity>();
            }
        }

        List<Tracked> snapshot;
        lock (_stateGate) snapshot = _tracked.Values.ToList();
        foreach (var tracked in snapshot)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await ProcessTrackedAsync(tracked, settings, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                tracked.NextCheckUtc = DateTime.UtcNow.AddMinutes(1);
                AppLogger.Instance.Error($"Recovery check failed for {tracked.Set.DisplayName}", ex.Message);
            }
        }

        Status = $"Watching · {snapshot.Count} archive{(snapshot.Count == 1 ? "" : "s")} tracked";
    }

    private async Task RefreshCatalogAsync(AppSettings settings, CancellationToken ct)
    {
        var roots = settings.EffectiveScanRoots();
        if (roots.Count == 0) return;
        IReadOnlyList<ArchiveSet> sets;
        try
        {
            var extensions = new HashSet<string>(settings.MonitoredExtensions, StringComparer.OrdinalIgnoreCase);
            sets = await _scanner.DiscoverAsync(roots, extensions, null, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLogger.Instance.Error("Archive discovery failed", ex.Message);
            return;
        }

        var minBytes = Math.Max(0, settings.MinArchiveSizeMb) * 1024L * 1024L;
        var presentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changed = false;
        lock (_stateGate)
        {
            foreach (var set in sets)
            {
                if (set.TotalBytes < minBytes) continue;
                presentIds.Add(set.Id);
                var signature = ArchiveGuard.Signature(set);
                if (_tracked.TryGetValue(set.Id, out var tracked))
                {
                    if (!string.Equals(tracked.Signature, signature, StringComparison.Ordinal))
                    {
                        tracked.Set = set;
                        tracked.Signature = signature;
                        tracked.LastActivityUtc = DateTime.UtcNow;
                        tracked.NextCheckUtc = DateTime.UtcNow;
                        tracked.ObservedExtraction = false;
                        tracked.Eligible = IsEligible(set, settings);
                        tracked.DestinationHint = null;
                        tracked.LastRecordedState = null;
                        _handledSignatures.Remove(signature);
                    }
                    else
                    {
                        tracked.Set = set;
                    }
                }
                else
                {
                    var now = DateTime.UtcNow;
                    var eligible = IsEligible(set, settings);
                    _tracked[set.Id] = new Tracked
                    {
                        Set = set,
                        Signature = signature,
                        Eligible = eligible,
                        FirstSeenUtc = now,
                        LastActivityUtc = now,
                        NextCheckUtc = now
                    };
                    changed = true;
                    if (eligible)
                    {
                        AppLogger.Instance.Info("Archive detected",
                            $"{set.DisplayName} ({Format.Bytes(set.TotalBytes)}, {set.Volumes.Count} volume{(set.Volumes.Count == 1 ? "" : "s")})");
                    }
                }
            }

            var removed = _tracked.Keys.Where(id => !presentIds.Contains(id)).ToList();
            foreach (var id in removed)
            {
                _tracked.Remove(id);
                changed = true;
            }
        }
        if (changed) CatalogChanged?.Invoke();
    }

    private async Task ProcessTrackedAsync(Tracked tracked, AppSettings settings, CancellationToken ct)
    {
        var set = tracked.Set;
        var now = DateTime.UtcNow;
        if (tracked.NextCheckUtc > now) return;

        // Whole-machine scope catalogues pre-existing archives but ignores them
        // until something marks the set live: a rewrite (handled in the catalog
        // refresh) or an extractor touching this archive right now.
        if (!tracked.Eligible && !tracked.ObservedExtraction)
        {
            if (_activities.Count == 0 || FindExtractorActivity(set) is null)
            {
                tracked.NextCheckUtc = now.AddMinutes(2);
                return;
            }
            tracked.Eligible = true;
            tracked.ObservedExtraction = true;
            tracked.LastActivityUtc = now;
            tracked.NextCheckUtc = now;
        }

        var signature = ArchiveGuard.Signature(set);
        if (!string.Equals(signature, tracked.Signature, StringComparison.Ordinal))
        {
            tracked.Signature = signature;
            tracked.LastActivityUtc = now;
            tracked.NextCheckUtc = now;
            tracked.ObservedExtraction = false;
            tracked.DestinationHint = null;
            tracked.LastRecordedState = null;
        }

        var match = FindExtractorActivity(set);
        if (match is not null)
        {
            tracked.LastActivityUtc = now;
            tracked.ObservedExtraction = true;
            tracked.Eligible = true;
            if (!string.IsNullOrWhiteSpace(match.DestinationPath))
            {
                tracked.DestinationHint = match.DestinationPath;
            }
            if (tracked.LastRecordedState != RecoveryState.Extracting)
            {
                tracked.LastRecordedState = RecoveryState.Extracting;
                UpsertRecord(tracked, RecoveryState.Extracting, settings.RecoveryModeValue,
                    $"Extraction detected via {match.ProcessName}. Waiting for it to finish.");
            }
            tracked.NextCheckUtc = now.AddSeconds(3);
            return;
        }

        var settle = TimeSpan.FromSeconds(Math.Max(3, settings.SettleSeconds));
        var newestArchiveWrite = GetNewestWrite(set);
        var quietFor = now - (newestArchiveWrite > tracked.LastActivityUtc ? newestArchiveWrite : tracked.LastActivityUtc);
        if (quietFor < settle)
        {
            tracked.NextCheckUtc = now.AddSeconds(2);
            return;
        }
        if (ArchiveGuard.HasDownloadMarkers(set))
        {
            tracked.LastActivityUtc = now;
            tracked.NextCheckUtc = now.AddSeconds(5);
            return;
        }
        if (_handledSignatures.Contains(tracked.Signature)) return;
        if (settings.OnlyObservedExtractions && !tracked.ObservedExtraction)
        {
            tracked.LastRecordedState = RecoveryState.Skipped;
            UpsertRecord(tracked, RecoveryState.Skipped, settings.RecoveryModeValue,
                "This archive was already extracted before monitoring began. It is left untouched by this setting.");
            _handledSignatures.Add(tracked.Signature);
            return;
        }

        // Extraction tools routinely keep archives open for a moment after writing.
        if (!ArchiveGuard.VolumesIdle(set, TimeSpan.FromSeconds(1), out _))
        {
            tracked.NextCheckUtc = now.AddSeconds(3);
            return;
        }

        tracked.LastRecordedState = RecoveryState.Verifying;
        AppLogger.Instance.Info("Verifying extraction", set.DisplayName);

        ArchiveInspection inspection;
        try
        {
            inspection = await _inspector.InspectAsync(set, deep: true,
                tracked.DestinationHint, null, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            tracked.LastRecordedState = RecoveryState.Failed;
            UpsertRecord(tracked, RecoveryState.Failed, settings.RecoveryModeValue,
                "Verification failed: " + ex.Message);
            tracked.NextCheckUtc = now.AddMinutes(2);
            _handledSignatures.Add(tracked.Signature);
            return;
        }

        tracked.LastVerificationUtc = DateTime.UtcNow;
        tracked.LastVerificationLevel = inspection.Level;

        switch (inspection.Status)
        {
            case ExtractionStatus.Extracted:
                tracked.ObservedExtraction = true;
                tracked.DestinationHint = inspection.ExtractedFolder;
                await HandleVerifiedAsync(tracked, inspection, settings, ct).ConfigureAwait(false);
                return;

            case ExtractionStatus.Partial:
            case ExtractionStatus.Modified:
            case ExtractionStatus.Unverifiable:
            case ExtractionStatus.PasswordProtected:
            case ExtractionStatus.IncompleteSet:
            case ExtractionStatus.Error:
                tracked.LastRecordedState = RecoveryState.Skipped;
                UpsertRecord(tracked, RecoveryState.Skipped, settings.RecoveryModeValue,
                    inspection.Summary + (string.IsNullOrWhiteSpace(inspection.Error)
                        ? "" : " " + inspection.Error));
                tracked.NextCheckUtc = now.AddMinutes(2);
                return;

            case ExtractionStatus.NotExtracted:
            default:
                if (tracked.Record is not null &&
                    tracked.Record.StateValue is RecoveryState.Extracting or RecoveryState.Detected)
                {
                    tracked.LastRecordedState = RecoveryState.Skipped;
                    UpsertRecord(tracked, RecoveryState.Skipped, settings.RecoveryModeValue,
                        "No verified extracted copy is present. The archive is being kept.");
                }
                tracked.NextCheckUtc = now.AddMinutes(2);
                return;
        }
    }

    private async Task HandleVerifiedAsync(
        Tracked tracked,
        ArchiveInspection inspection,
        AppSettings settings,
        CancellationToken ct)
    {
        var set = tracked.Set;
        var mode = settings.RecoveryModeValue;
        var canAuto = mode == RecoveryMode.Automatic;
        var sizeOnly = inspection.Level == VerificationLevel.Sizes;

        if (canAuto && sizeOnly && !settings.AllowSizeOnlyAutoDelete)
        {
            tracked.LastRecordedState = RecoveryState.AwaitingConfirmation;
            var record = UpsertRecord(tracked, RecoveryState.AwaitingConfirmation, mode,
                "Verified by name and size. Checksum or decrypted-content verification is unavailable, so automatic removal needs your approval.");
            RaiseApproval(record);
            _handledSignatures.Add(tracked.Signature);
            return;
        }

        if (!canAuto)
        {
            var state = mode == RecoveryMode.Manual ? RecoveryState.Ready : RecoveryState.AwaitingConfirmation;
            tracked.LastRecordedState = state;
            var record = UpsertRecord(tracked, state, mode,
                inspection.Verification?.Summary ?? inspection.Summary);
            if (state == RecoveryState.AwaitingConfirmation)
            {
                RaiseApproval(record);
            }
            else
            {
                RaiseToast($"{set.DisplayName} is fully extracted. {Format.Bytes(set.TotalBytes)} can be recovered.");
                RaiseRecord(record);
            }
            _handledSignatures.Add(tracked.Signature);
            return;
        }

        tracked.LastRecordedState = RecoveryState.Verifying;
        await _removalGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var outcome = await RemovePreverifiedAsync(inspection, set, settings, ct).ConfigureAwait(false);
            if (outcome.Removed)
            {
                tracked.LastRecordedState = RecoveryState.Removed;
                var record = UpsertRecord(tracked, RecoveryState.Removed, mode, outcome.Message,
                    outcome.RecoveredBytes, outcome.Report?.UsedRecycleBin == true);
                record.ArchiveBytes = outcome.ArchiveBytes;
                record.DecidedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                _database.UpsertRecovery(record);
                _handledSignatures.Add(tracked.Signature);
                RaiseRecord(record);
                RaiseToast($"{set.DisplayName}: {outcome.Message}");
            }
            else
            {
                tracked.LastRecordedState = RecoveryState.AwaitingConfirmation;
                var record = UpsertRecord(tracked, RecoveryState.AwaitingConfirmation, mode,
                    "Automatic removal held back. " + outcome.Message);
                RaiseApproval(record);
                _handledSignatures.Add(tracked.Signature);
            }
        }
        finally
        {
            _removalGate.Release();
        }
    }

    private async Task<RemovalOutcome> RemovePreverifiedAsync(
        ArchiveInspection inspection,
        ArchiveSet set,
        AppSettings settings,
        CancellationToken ct)
    {
        // Reuse a fresh inspection without reading every extracted file a second time.
        // The archive fingerprint, destination snapshot and process guards are rechecked.
        var outcome = new RemovalOutcome
        {
            Inspection = inspection,
            ArchiveBytes = set.TotalBytes
        };
        if (inspection.Status != ExtractionStatus.Extracted)
        {
            outcome.Message = inspection.Summary;
            return outcome;
        }
        if (inspection.Verification is null || string.IsNullOrWhiteSpace(inspection.ExtractedFolder))
        {
            outcome.Message = "No verification snapshot is available.";
            return outcome;
        }
        if (!Directory.Exists(inspection.ExtractedFolder))
        {
            outcome.Message = "The extracted folder disappeared.";
            return outcome;
        }
        if (!ExtractionVerifier.RecheckSnapshot(inspection.Verification, out var changed))
        {
            outcome.Message = $"{changed:N0} extracted file(s) changed after verification.";
            return outcome;
        }
        if (ArchiveGuard.HasDownloadMarkers(set))
        {
            outcome.Message = "A download still appears active.";
            return outcome;
        }
        var fingerprint = ArchiveGuard.Capture(set);
        if (fingerprint.Volumes.Count != set.Volumes.Count)
        {
            outcome.Message = "The archive set changed after verification.";
            return outcome;
        }
        foreach (var volume in fingerprint.Volumes)
        {
            if (volume.ModifiedTicks > inspection.CheckedUtc.Ticks)
            {
                outcome.Message = "The archive changed after verification.";
                return outcome;
            }
        }
        if (ArchiveGuard.ExtractorsTouchSet(set, inspection.ExtractedFolder, _activities, out var activity))
        {
            outcome.Message = $"{activity!.ProcessName} is still using this archive.";
            return outcome;
        }
        if (!ArchiveGuard.VolumesIdle(set, TimeSpan.FromSeconds(2), out var blocker))
        {
            outcome.Message = blocker ?? "The archive is in use.";
            return outcome;
        }

        var volumes = set.Volumes.Where(File.Exists)
            .Select(v => (Path: v, Size: new FileInfo(v).Length)).ToList();
        if (volumes.Count != set.Volumes.Count)
        {
            outcome.Message = "One or more volumes disappeared.";
            return outcome;
        }
        var report = await FileDeleter.DeleteFilesAsync(volumes, settings.UseRecycleBin,
            allowAutoProtected: false, progress: null, ct).ConfigureAwait(false);
        outcome.Report = report;
        if (report.AllSucceeded)
        {
            outcome.Removed = true;
            outcome.ArchiveBytes = volumes.Sum(v => v.Size);
            outcome.RecoveredBytes = settings.UseRecycleBin ? 0 : outcome.ArchiveBytes;
            outcome.Message = settings.UseRecycleBin
                ? $"Moved to the Recycle Bin. Empty the bin to free {Format.Bytes(outcome.ArchiveBytes)}."
                : $"Removed and reclaimed {Format.Bytes(outcome.ArchiveBytes)}.";
            AppLogger.Instance.Info("Automatic archive removal succeeded", outcome.Message + " " + set.DisplayName);
        }
        else
        {
            outcome.Message = report.Items.FirstOrDefault(i => !i.Success)?.Error ??
                              "The archive could not be removed.";
            AppLogger.Instance.Warn("Automatic archive removal failed", outcome.Message);
        }
        return outcome;
    }

    /// <summary>
    /// Whole-machine scope only acts on archives that arrived while the engine
    /// was running, or that an extractor was observed working on. Old archives
    /// found on every drive are catalogued but never inspected or queued, which
    /// keeps the first sweep from crawling through years of backups.
    /// </summary>
    private bool IsEligible(ArchiveSet set, AppSettings settings)
    {
        if (settings.MonitorSelectedFoldersOnly) return true;
        return GetNewestWrite(set) >= _startedUtc.AddMinutes(-2);
    }

    private ExtractorActivity? FindExtractorActivity(ArchiveSet set)
    {
        foreach (var activity in _activities)
        {
            if (activity.ArchivePath is not null &&
                set.Volumes.Any(v => string.Equals(PathPolicy.Normalize(v),
                    PathPolicy.Normalize(activity.ArchivePath), StringComparison.OrdinalIgnoreCase)) &&
                activity.IsExtraction)
            {
                return activity;
            }
        }
        return null;
    }

    private static DateTime GetNewestWrite(ArchiveSet set)
    {
        var newest = DateTime.MinValue;
        foreach (var volume in set.Volumes)
        {
            try
            {
                var time = File.GetLastWriteTimeUtc(volume);
                if (time > newest) newest = time;
            }
            catch { }
        }
        return newest;
    }

    private RecoveryRecord UpsertRecord(
        Tracked tracked,
        RecoveryState state,
        RecoveryMode mode,
        string message,
        long recoveredBytes = 0,
        bool movedToRecycleBin = false)
    {
        tracked.Record ??= new RecoveryRecord
        {
            ArchivePath = tracked.Set.FirstVolumePath,
            ArchiveName = tracked.Set.DisplayName,
            VolumesEncoded = string.Join('|', tracked.Set.Volumes),
            ArchiveBytes = tracked.Set.TotalBytes,
            Destination = tracked.DestinationHint ?? "",
            Mode = mode.ToString(),
            CreatedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };
        tracked.Record.State = state.ToString();
        tracked.Record.Mode = mode.ToString();
        tracked.Record.Message = message;
        tracked.Record.ArchiveBytes = tracked.Set.TotalBytes;
        tracked.Record.Verification = tracked.LastVerificationLevel.ToString();
        tracked.Record.RecoveredBytes = recoveredBytes;
        tracked.Record.UndoAvailable = movedToRecycleBin;
        if (tracked.DestinationHint is not null) tracked.Record.Destination = tracked.DestinationHint;
        if (state is RecoveryState.Removed or RecoveryState.Skipped or RecoveryState.Ignored or RecoveryState.Failed)
        {
            tracked.Record.DecidedUnix ??= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }
        _database.UpsertRecovery(tracked.Record);
        return tracked.Record;
    }

    private void RaiseApproval(RecoveryRecord record)
    {
        _database.UpsertRecovery(record);
        RaiseRecord(record);
        try { ApprovalRequested?.Invoke(record); } catch { }
        var settings = _settingsAccessor();
        if (settings.NotificationsEnabled)
        {
            RaiseToast($"{record.ArchiveName} is safely extracted. {Format.Bytes(record.ArchiveBytes)} can be recovered — approval needed.");
        }
    }

    private void RaiseRecord(RecoveryRecord record)
    {
        try { RecordChanged?.Invoke(record); } catch { }
    }

    private void RaiseToast(string message)
    {
        if (!_settingsAccessor().NotificationsEnabled) return;
        try { ToastRequested?.Invoke(message); } catch { }
    }

    public async Task<RemovalOutcome> ApproveAsync(string recordId, CancellationToken ct)
    {
        var record = _database.GetRecoveryRecords(2000).FirstOrDefault(r => r.Id == recordId);
        var failure = new RemovalOutcome();
        if (record is null)
        {
            failure.Message = "That recovery record no longer exists.";
            return failure;
        }
        if (record.StateValue is not (RecoveryState.AwaitingConfirmation or RecoveryState.Ready))
        {
            failure.Message = "This record is not waiting for a decision.";
            return failure;
        }
        var set = RebuildSet(record);
        if (set is null)
        {
            record.Message = "The archive set could not be rebuilt. One or more volumes are missing or renamed.";
            record.State = RecoveryState.Failed.ToString();
            record.DecidedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            _database.UpsertRecovery(record);
            RaiseRecord(record);
            failure.Message = record.Message;
            return failure;
        }

        await _removalGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var settings = _settingsAccessor();
            var outcome = await _removal.RemoveAsync(set, record.Destination,
                allowSizeOnly: true, allowAutoProtected: true, settings.UseRecycleBin, null, ct)
                .ConfigureAwait(false);
            record.ArchivePath = set.FirstVolumePath;
            record.VolumesEncoded = string.Join('|', set.Volumes);
            record.ArchiveBytes = set.TotalBytes;
            record.Message = outcome.Message;
            record.Verification = outcome.Inspection?.Level.ToString() ?? record.Verification;
            record.Destination = outcome.Inspection?.ExtractedFolder ?? record.Destination;
            if (outcome.Removed)
            {
                record.State = RecoveryState.Removed.ToString();
                record.DecidedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                record.RecoveredBytes = outcome.RecoveredBytes;
                record.UndoAvailable = outcome.Report?.UsedRecycleBin == true;
                _handledSignatures.Add(ArchiveGuard.Signature(set));
                RaiseToast($"{set.DisplayName}: {outcome.Message}");
            }
            else
            {
                record.State = RecoveryState.AwaitingConfirmation.ToString();
            }
            _database.UpsertRecovery(record);
            RaiseRecord(record);
            return outcome;
        }
        finally
        {
            _removalGate.Release();
        }
    }

    public async Task DenyAsync(string recordId)
    {
        var record = _database.GetRecoveryRecords(2000).FirstOrDefault(r => r.Id == recordId);
        if (record is null) return;
        record.State = RecoveryState.Ignored.ToString();
        record.Message = "Kept at your request.";
        record.DecidedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _database.UpsertRecovery(record);
        var set = RebuildSet(record);
        if (set is not null) _handledSignatures.Add(ArchiveGuard.Signature(set));
        RaiseRecord(record);
        await Task.CompletedTask;
    }

    public async Task<RemovalOutcome> RemoveInspectionAsync(
        ArchiveInspection inspection,
        bool allowSizeOnly,
        bool? useRecycleBin,
        CancellationToken ct)
    {
        await _removalGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var settings = _settingsAccessor();
            var outcome = await _removal.RemoveAsync(inspection.Set, inspection.ExtractedFolder,
                allowSizeOnly, allowAutoProtected: true, useRecycleBin ?? settings.UseRecycleBin, null, ct)
                .ConfigureAwait(false);
            var record = new RecoveryRecord
            {
                ArchivePath = inspection.Set.FirstVolumePath,
                ArchiveName = inspection.Set.DisplayName,
                VolumesEncoded = string.Join('|', inspection.Set.Volumes),
                ArchiveBytes = inspection.Set.TotalBytes,
                Destination = outcome.Inspection?.ExtractedFolder ?? inspection.ExtractedFolder ?? "",
                Mode = RecoveryMode.Manual.ToString(),
                Verification = (outcome.Inspection?.Level ?? VerificationLevel.None).ToString(),
                State = (outcome.Removed ? RecoveryState.Removed : RecoveryState.Failed).ToString(),
                Message = outcome.Message,
                RecoveredBytes = outcome.RecoveredBytes,
                DecidedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                UndoAvailable = outcome.Report?.UsedRecycleBin == true
            };
            _database.UpsertRecovery(record);
            if (outcome.Removed)
            {
                _handledSignatures.Add(ArchiveGuard.Signature(inspection.Set));
                RaiseToast(record.Message);
            }
            RaiseRecord(record);
            return outcome;
        }
        finally
        {
            _removalGate.Release();
        }
    }

    public static ArchiveSet? RebuildSet(RecoveryRecord record)
    {
        var volumes = record.Volumes.Where(File.Exists).ToList();
        if (volumes.Count == 0) return null;
        var sets = ArchiveSetResolver.Resolve(volumes);
        var match = sets.FirstOrDefault(s =>
            s.Volumes.Any(v => volumes.Contains(v, StringComparer.OrdinalIgnoreCase)));
        return match;
    }

    private void RebuildWatchers()
    {
        DisposeWatchers();
        var settings = _settingsAccessor();
        foreach (var root in settings.EffectiveWatchRoots())
        {
            try
            {
                var watcher = new FileSystemWatcher(root.Path)
                {
                    IncludeSubdirectories = root.Recursive,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                                   NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 64 * 1024,
                    EnableRaisingEvents = true
                };
                watcher.Created += OnFileSystemEvent;
                watcher.Changed += OnFileSystemEvent;
                watcher.Deleted += OnFileSystemEvent;
                watcher.Renamed += OnFileSystemRenamed;
                watcher.Error += OnWatcherError;
                _watchers.Add(watcher);
            }
            catch (Exception ex)
            {
                AppLogger.Instance.Warn($"Could not watch {root.Path}.", ex.Message);
            }
        }
    }

    private void OnFileSystemEvent(object sender, FileSystemEventArgs e)
    {
        _lastFsEventUtc = DateTime.UtcNow;
        _catalogDirty = true;
    }

    private void OnFileSystemRenamed(object sender, RenamedEventArgs e)
    {
        _lastFsEventUtc = DateTime.UtcNow;
        _catalogDirty = true;
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        _lastFsEventUtc = DateTime.UtcNow;
        _catalogDirty = true;
        AppLogger.Instance.Warn("File watcher buffer overflow; a full refresh will run.", e.GetException().Message);
    }

    private void DisposeWatchers()
    {
        foreach (var watcher in _watchers)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            catch { }
        }
        _watchers.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _removalGate.Dispose();
    }

    private sealed class Tracked
    {
        public required ArchiveSet Set { get; set; }
        public required string Signature { get; set; }
        public bool Eligible { get; set; } = true;
        public DateTime FirstSeenUtc { get; set; }
        public DateTime LastActivityUtc { get; set; }
        public DateTime LastVerificationUtc { get; set; }
        public DateTime NextCheckUtc { get; set; }
        public bool ObservedExtraction { get; set; }
        public string? DestinationHint { get; set; }
        public RecoveryRecord? Record { get; set; }
        public RecoveryState? LastRecordedState { get; set; }
        public VerificationLevel LastVerificationLevel { get; set; } = VerificationLevel.None;
    }
}
