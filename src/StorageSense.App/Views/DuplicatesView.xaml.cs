using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using StorageSense.App.Converters;
using StorageSense.App.Dialogs;
using StorageSense.Core;

namespace StorageSense.App.Views;

public sealed class DuplicateFileItem : INotifyPropertyChanged
{
    private bool _selected;

    public required FileEntry Entry { get; init; }
    public bool IsProtected { get; init; }
    public bool IsPolicyProtected { get; init; }
    public bool IsSelectable => !IsProtected;
    public bool IsElevatedProtected => IsPolicyProtected && !IsProtected;
    public string ProtectionNote => IsElevatedProtected
        ? "Protected location — deletable while elevated"
        : "Protected location — never removed here";
    public string Name => Entry.Name;
    public string Directory => Entry.Directory;
    public long Size => Entry.Size;
    public DateTime ModifiedUtc => Entry.ModifiedUtc;
    public string Glyph => FileGlyphConverter.GlyphFor(Entry.Extension);

    public bool IsSelected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            Raise();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class DuplicateGroupItem : INotifyPropertyChanged
{
    public required DuplicateGroup Group { get; init; }
    public string Title => Group.Files.Count > 0 ? Group.Files[0].Name : "Duplicate group";
    public string Subtitle => $"{Group.Files.Count} copies · {Format.Bytes(Group.Size)} each";
    public long ReclaimableBytes => Group.ReclaimableBytes;
    public long Size => Group.Size;
    public int Copies => Group.Files.Count;

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Refresh()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Title)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Subtitle)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ReclaimableBytes)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Size)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Copies)));
    }
}

public partial class DuplicatesView : UserControl, IAppPage
{
    private readonly ObservableCollection<DuplicateGroupItem> _groups = new();
    private readonly ObservableCollection<DuplicateFileItem> _files = new();
    private CancellationTokenSource? _cts;
    private DuplicateGroupItem? _active;
    private bool _busy;

    public DuplicatesView()
    {
        InitializeComponent();
        GroupList.ItemsSource = _groups;
        FileList.ItemsSource = _files;
        var settings = AppState.Current.Settings;
        SelectMinSize(settings.DuplicateMinSizeMb);
        IncludeProtectedBox.IsChecked = false;
        UpdateRootsLabel();
        UpdateIndexNote();

        // Rows are built with the current protection policy baked in, so arming
        // or dropping elevated mode has to rebuild the open group.
        AppState.Current.ElevationChanged += OnElevationChanged;
    }

    private void OnElevationChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(RebuildActiveGroup);
            return;
        }
        RebuildActiveGroup();
    }

    private void RebuildActiveGroup()
    {
        if (_active is null) return;
        ShowGroup(_active);
    }

    public Task ActivateAsync()
    {
        UpdateRootsLabel();
        UpdateIndexNote();
        return Task.CompletedTask;
    }

    private void SelectMinSize(int megabytes)
    {
        var wanted = megabytes <= 0 ? "0" : megabytes.ToString();
        foreach (var item in MinSizeBox.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag?.ToString() == wanted)
            {
                MinSizeBox.SelectedItem = item;
                return;
            }
        }
        MinSizeBox.SelectedIndex = megabytes switch
        {
            <= 0 => 0,
            <= 1 => 1,
            <= 10 => 2,
            <= 100 => 3,
            _ => 4
        };
    }

    private long SelectedMinBytes()
    {
        var tag = (MinSizeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "1";
        return long.TryParse(tag, out var mb) ? Math.Max(0, mb) * 1024L * 1024L : 1024L * 1024L;
    }

    private void UpdateRootsLabel()
    {
        var state = AppState.Current;
        var roots = state.Settings.ScanRoots.Count > 0 ? state.Settings.ScanRoots : PathPolicy.DriveRoots().ToList();
        RootsText.Text = roots.Count == 0
            ? "No scan roots configured"
            : "Roots: " + string.Join("  ·  ", roots.Select(r => r.TrimEnd('\\')));
        RootsText.ToolTip = RootsText.Text;
    }

    private void UpdateIndexNote()
    {
        try
        {
            var db = AppState.Current.Database;
            var files = db.GetTotalFiles();
            var roots = db.GetRoots();
            IndexNoteText.Text = files > 0
                ? $"Index holds {files:N0} files across {roots.Count} root{(roots.Count == 1 ? "" : "s")}. Only files above the minimum are hashed."
                : "No index yet — the first scan will index your configured roots, then hash candidates.";
        }
        catch
        {
            IndexNoteText.Text = "The local index is unavailable.";
        }
    }

    private async void ScanDuplicates_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            _cts?.Cancel();
            AppState.Current.CancelScan();
            return;
        }

        var state = AppState.Current;
        var databaseFiles = state.Database.GetTotalFiles();
        if (databaseFiles == 0)
        {
            var answer = ConfirmDialog.Ask(Window.GetWindow(this),
                "Index your drives first?",
                "Duplicate detection hashes files from the local index. There is no index yet, so StorageSense will index the configured roots first, then look for copies. The scan can be cancelled and runs in the background.",
                "Index and scan",
                $"Roots: {state.ShortScanRoots()}\nMinimum duplicate size: {Format.Bytes(SelectedMinBytes())}",
                danger: false);
            if (!answer.Confirmed) return;
        }

        _busy = true;
        DeleteAllSafeButton.IsEnabled = false;
        _cts = new CancellationTokenSource();
        ScanDuplicatesLabel.Text = "Cancel scan";
        DupProgressCard.Visibility = Visibility.Visible;
        DupPhaseText.Text = databaseFiles == 0 ? "Building the index…" : "Scanning the index…";
        DupCountText.Text = "";
        DupPathText.Text = "";
        DupBar.IsIndeterminate = true;
        try
        {
            if (databaseFiles == 0)
            {
                var indexProgress = new Progress<ScanProgress>(p =>
                {
                    DupPhaseText.Text = p.Phase == ScanPhase.Enumerating ? "Indexing files…" : p.Phase.ToString();
                    DupCountText.Text = $"{p.FilesSeen:N0} files · {Format.Bytes(p.BytesSeen)}";
                    DupPathText.Text = p.CurrentPath;
                });
                var scan = await state.RunScanAsync(indexProgress, _cts.Token);
                if (scan is null)
                {
                    DupPhaseText.Text = "Indexing stopped";
                    return;
                }
                UpdateIndexNote();
            }

            DupPhaseText.Text = "Hashing candidate files…";
            DupBar.IsIndeterminate = true;
            // Elevated mode means no exclusions, so the scope switch is forced on
            // and shown as on rather than silently widened behind the checkbox.
            if (AppStateUnlock.IsElevated) IncludeProtectedBox.IsChecked = true;
            var options = new DuplicateScanOptions
            {
                Roots = state.Settings.ScanRoots.Count > 0
                    ? state.Settings.ScanRoots
                    : StorageScanner.NormalizeRoots(PathPolicy.DriveRoots()),
                MinSizeBytes = SelectedMinBytes(),
                IncludeProtectedPaths = IncludeProtectedBox.IsChecked == true || AppStateUnlock.IsElevated
            };
            var progress = new Progress<DuplicateScanProgress>(p =>
            {
                DupPhaseText.Text = p.Phase;
                DupBar.IsIndeterminate = p.TotalToHash <= 0;
                if (p.TotalToHash > 0)
                    DupBar.Value = Math.Clamp(p.FilesHashed * 100.0 / p.TotalToHash, 0, 100);
                DupCountText.Text = $"{p.FilesHashed:N0} of {p.TotalToHash:N0} hashed · {p.GroupsFound:N0} groups";
                DupPathText.Text = p.CurrentPath;
            });
            var result = await state.Duplicates.ScanAsync(options, progress, _cts.Token);
            ApplyResults(result);
        }
        catch (OperationCanceledException)
        {
            DupPhaseText.Text = "Scan cancelled";
            state.Notify("Duplicate scan cancelled.");
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error("Duplicate scan failed.", ex.Message);
            state.Notify("Duplicate scan failed: " + ex.Message);
        }
        finally
        {
            _busy = false;
            _cts?.Dispose();
            _cts = null;
            ScanDuplicatesLabel.Text = "Find duplicates";
            DupProgressCard.Visibility = Visibility.Collapsed;
            DupBar.IsIndeterminate = false;
            DeleteAllSafeButton.IsEnabled = _groups.Count > 0 && !_busy;
            UpdateIndexNote();
        }
    }

    private void ApplyResults(DuplicateScanResult result)
    {
        _groups.Clear();
        _files.Clear();
        _active = null;
        NoSelectionCard.Visibility = Visibility.Visible;
        DetailCard.Visibility = Visibility.Collapsed;

        foreach (var group in result.Groups
                     .OrderByDescending(g => g.ReclaimableBytes)
                     .ThenByDescending(g => g.Size))
        {
            _groups.Add(new DuplicateGroupItem { Group = group });
        }

        var count = _groups.Count;
        GroupCountText.Text = count == 0 ? "No groups" : count == 1 ? "1 group" : $"{count:N0} groups";
        ReclaimSummaryText.Text = count == 0
            ? $"No duplicate files at or above {Format.Bytes(SelectedMinBytes())}."
            : $"{Format.Bytes(_groups.Sum(g => g.ReclaimableBytes))} reclaimable if you keep one copy of each.";
        GroupEmptyText.Visibility = _groups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        GroupEmptyText.Text = count == 0
            ? "No duplicates matched. Lower the minimum size or index more folders and try again."
            : "Run a scan to look for copies.";
        DeleteAllSafeButton.IsEnabled = count > 0;
        if (count > 0) GroupList.SelectedIndex = 0;
        AppState.Current.Notify(count == 0
            ? "Duplicate scan complete — nothing matched."
            : $"Duplicate scan complete: {count:N0} group{(count == 1 ? "" : "s")}, {Format.Bytes(_groups.Sum(g => g.ReclaimableBytes))} reclaimable.");
    }

    private void GroupList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GroupList.SelectedItem is not DuplicateGroupItem item) return;
        ShowGroup(item);
    }

    private void ShowGroup(DuplicateGroupItem item)
    {
        foreach (var file in _files) file.PropertyChanged -= File_PropertyChanged;
        _files.Clear();
        _active = item;
        foreach (var entry in item.Group.Files.OrderByDescending(f => f.Size))
        {
            var policyProtected = PathPolicy.IsAutoProtected(entry.Path) || PathPolicy.IsHardProtected(entry.Path);
            var file = new DuplicateFileItem
            {
                Entry = entry,
                IsPolicyProtected = policyProtected,
                IsProtected = policyProtected && !AppStateUnlock.IsElevated,
                IsSelected = false
            };
            file.PropertyChanged += File_PropertyChanged;
            _files.Add(file);
        }

        NoSelectionCard.Visibility = Visibility.Collapsed;
        DetailCard.Visibility = Visibility.Visible;
        DetailTitle.Text = item.Title;
        DetailCopies.Text = $"{item.Copies} copies";
        DetailSize.Text = Format.Bytes(item.Size);
        DetailHash.Text = item.Group.Hash;
        DetailReclaim.Text = $"{Format.Bytes(item.ReclaimableBytes)} reclaimable";
        UpdateSelectionState();
    }

    private void File_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DuplicateFileItem.IsSelected)) UpdateSelectionState();
    }

    private void UpdateSelectionState()
    {
        var selected = _files.Where(f => f.IsSelected && f.IsSelectable).ToList();
        var selectedBytes = selected.Sum(f => f.Size);
        var remaining = _files.Count - selected.Count;
        SelectionSummary.Text = selected.Count == 0
            ? "Nothing selected."
            : $"{selected.Count} selected · {Format.Bytes(selectedBytes)}";
        if (_files.Count == 0)
        {
            SelectionDetail.Text = "At least one copy always stays on disk.";
        }
        else if (remaining <= 0)
        {
            SelectionDetail.Text = "This selection would remove every copy. Deselect one to continue.";
        }
        else if (_active is not null && selected.Count > 0)
        {
            SelectionDetail.Text = $"{remaining} cop{(remaining == 1 ? "y" : "ies")} will remain. The last copy is protected automatically.";
        }
        else
        {
            SelectionDetail.Text = "At least one copy always stays on disk.";
        }
        DeleteSelectedButton.IsEnabled = selected.Count > 0 && remaining > 0;
        if (_active is not null)
        {
            var selectedSet = selected.Select(s => s.Entry.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            DetailReclaim.Text = $"{Format.Bytes(_files.Where(f => !selectedSet.Contains(f.Entry.Path)).Sum(f => f.Size))} staying";
        }
    }

    private void SelectSafe_Click(object sender, RoutedEventArgs e)
    {
        if (_active is null) return;
        var candidates = AppStateUnlock.IsElevated
            ? DuplicateFinder.SelectElevatedDeletionCandidates(_active.Group)
            : DuplicateFinder.SelectSafeDeletionCandidates(_active.Group);
        var safe = candidates
            .Select(f => f.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in _files)
            file.IsSelected = safe.Contains(file.Entry.Path) && !file.IsProtected;
        UpdateSelectionState();
    }

    private void UpdateGroupSummary()
    {
        var count = _groups.Count;
        GroupCountText.Text = count == 0 ? "No groups" : count == 1 ? "1 group" : $"{count:N0} groups";
        ReclaimSummaryText.Text = count == 0
            ? "No duplicate groups remain."
            : $"{Format.Bytes(_groups.Sum(g => g.ReclaimableBytes))} reclaimable if you keep one copy of each.";
        GroupEmptyText.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        GroupEmptyText.Text = count == 0
            ? "No duplicate groups remain."
            : "Run a scan to look for copies.";
        DeleteAllSafeButton.IsEnabled = count > 0 && !_busy;
    }

    private List<(DuplicateGroupItem Group, FileEntry Entry)> BuildSafeDeletionPlan()
    {
        // Elevated: every extra copy is fair game, and the copy that lives deepest
        // in the system is the one kept — a duplicate inside Windows never costs
        // you the loose copy in Downloads, it costs you the loose copy.
        var elevated = AppStateUnlock.IsElevated;
        var plan = new List<(DuplicateGroupItem, FileEntry)>();
        foreach (var item in _groups)
        {
            if (item.Group.Files.Count < 2) continue;
            var candidates = elevated
                ? DuplicateFinder.SelectElevatedDeletionCandidates(item.Group)
                : DuplicateFinder.SelectSafeDeletionCandidates(item.Group)
                    .Where(f => !PathPolicy.IsAutoProtected(f.Path) && !PathPolicy.IsHardProtected(f.Path));
            foreach (var file in candidates) plan.Add((item, file));
        }
        return plan;
    }

    private async void DeleteAllSafe_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var elevated = AppStateUnlock.IsElevated;
        var plan = BuildSafeDeletionPlan();
        if (plan.Count == 0)
        {
            AppState.Current.Notify(elevated
                ? "Nothing left to remove safely. Every group has a single copy, and the last copy always stays."
                : "No extra copies can be removed safely. Every group would lose its last copy, or every extra copy is protected.");
            return;
        }

        var bytes = plan.Sum(p => p.Entry.Size);
        var groupCount = plan.Select(p => p.Group).Distinct().Count();
        var preview = string.Join("\n", plan.Take(6).Select(p => p.Entry.Path));
        if (plan.Count > 6) preview += $"\n… and {plan.Count - 6} more";
        var answer = ConfirmDialog.Ask(Window.GetWindow(this),
            $"Remove {plan.Count:N0} safe copies?",
            elevated
                ? $"One copy stays in every group. This touches {groupCount:N0} group{(groupCount == 1 ? "" : "s")}, protected system locations included, and the copy kept is the one closest to the system. Only files whose SHA-256 hash matches the copy being kept are removed."
                : $"One copy stays in every group. This touches {groupCount:N0} group{(groupCount == 1 ? "" : "s")} and skips protected system files. Only files whose SHA-256 hash matches the copy being kept are removed.",
            plan.Count == 1 ? "Remove copy" : $"Remove {plan.Count:N0} copies",
            preview,
            danger: true,
            showRecycleOption: true,
            recycleDefault: AppState.Current.Settings.UseRecycleBin);
        if (!answer.Confirmed) return;

        _busy = true;
        DeleteAllSafeButton.IsEnabled = false;
        DeleteSelectedButton.IsEnabled = false;
        DupProgressCard.Visibility = Visibility.Visible;
        DupPhaseText.Text = "Removing safe copies…";
        DupCountText.Text = "";
        DupBar.IsIndeterminate = false;
        DupBar.Value = 0;
        DupPathText.Text = "";
        try
        {
            var progress = new Progress<DeleteProgress>(p =>
            {
                DupBar.Value = p.Total <= 0 ? 0 : Math.Clamp(p.Processed * 100.0 / p.Total, 0, 100);
                DupCountText.Text = $"{p.Processed:N0} of {p.Total:N0}";
                DupPathText.Text = p.CurrentPath;
            });
            var report = await FileDeleter.DeleteFilesAsync(
                plan.Select(p => (p.Entry.Path, p.Entry.Size)).ToList(),
                answer.UseRecycleBin,
                allowAutoProtected: false,
                progress,
                CancellationToken.None);
            var succeeded = report.Items.Where(i => i.Success).Select(i => i.Path)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (succeeded.Count > 0) AppState.Current.Database.RemoveFiles(succeeded);

            foreach (var item in _groups.ToList())
            {
                item.Group.Files.RemoveAll(f => succeeded.Contains(f.Path));
                item.Refresh();
            }
            foreach (var empty in _groups.Where(g => g.Group.Files.Count < 2).ToList())
                _groups.Remove(empty);

            if (_active is null || !_groups.Contains(_active))
            {
                _active = null;
                _files.Clear();
                DetailCard.Visibility = Visibility.Collapsed;
                NoSelectionCard.Visibility = Visibility.Visible;
                if (_groups.Count > 0) GroupList.SelectedIndex = 0;
            }
            else
            {
                ShowGroup(_active);
            }
            UpdateGroupSummary();

            if (report.AllSucceeded)
            {
                AppState.Current.Notify(answer.UseRecycleBin
                    ? $"{succeeded.Count:N0} copies moved to the Recycle Bin · {Format.Bytes(bytes)}. Empty the bin to free the space."
                    : $"{succeeded.Count:N0} copies removed · {Format.Bytes(report.ReclaimedBytes)} reclaimed.");
            }
            else
            {
                AppState.Current.Notify($"{report.Succeeded:N0} removed, {report.Failed:N0} could not be removed. The index keeps any failures.");
            }
            AppLogger.Instance.Info("Bulk duplicate removal",
                $"{report.Succeeded} removed, {report.Failed} failed, {Format.Bytes(bytes)} selected.");
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error("Bulk duplicate removal failed.", ex.Message);
            AppState.Current.Notify("Removal failed: " + ex.Message);
        }
        finally
        {
            _busy = false;
            DupProgressCard.Visibility = Visibility.Collapsed;
            DeleteAllSafeButton.IsEnabled = _groups.Count > 0;
            DeleteSelectedButton.IsEnabled = _active is not null &&
                                              _files.Any(f => f.IsSelected && f.IsSelectable);
            UpdateIndexNote();
        }
    }

    private void OpenLocation_Click(object sender, RoutedEventArgs e)
    {
        var file = _files.FirstOrDefault();
        if (file is null) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{file.Entry.Path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppState.Current.Notify("Could not open Explorer: " + ex.Message);
        }
    }

    private async void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        if (_active is null || _busy) return;
        var selected = _files.Where(f => f.IsSelected && f.IsSelectable).ToList();
        if (selected.Count == 0) return;
        if (_files.Count - selected.Count <= 0)
        {
            AppState.Current.Notify("At least one copy must remain. Deselect one file.");
            return;
        }

        var preview = string.Join("\n", selected.Take(6).Select(f => f.Entry.Path));
        if (selected.Count > 6) preview += $"\n… and {selected.Count - 6} more";
        var answer = ConfirmDialog.Ask(Window.GetWindow(this),
            $"Remove {selected.Count} duplicate cop{(selected.Count == 1 ? "y" : "ies")}?",
            $"Every selected file has the same SHA-256 hash as the copy being kept. {_files.Count - selected.Count} cop{(_files.Count - selected.Count == 1 ? "y" : "ies")} will remain in this group.",
            selected.Count == 1 ? "Remove copy" : $"Remove {selected.Count} copies",
            preview,
            danger: true,
            showRecycleOption: true,
            recycleDefault: AppState.Current.Settings.UseRecycleBin);
        if (!answer.Confirmed) return;

        _busy = true;
        DeleteSelectedButton.IsEnabled = false;
        DeleteAllSafeButton.IsEnabled = false;
        DupProgressCard.Visibility = Visibility.Visible;
        DupPhaseText.Text = "Removing selected copies…";
        DupCountText.Text = "";
        DupBar.IsIndeterminate = false;
        DupBar.Value = 0;
        DupPathText.Text = "";
        try
        {
            var progress = new Progress<DeleteProgress>(p =>
            {
                DupBar.Value = p.Total <= 0 ? 0 : Math.Clamp(p.Processed * 100.0 / p.Total, 0, 100);
                DupCountText.Text = $"{p.Processed:N0} of {p.Total:N0}";
                DupPathText.Text = p.CurrentPath;
            });
            var report = await FileDeleter.DeleteFilesAsync(
                selected.Select(f => (f.Entry.Path, f.Size)).ToList(),
                answer.UseRecycleBin,
                allowAutoProtected: false,
                progress,
                CancellationToken.None);
            var succeeded = report.Items.Where(i => i.Success).Select(i => i.Path)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var file in selected.Where(f => succeeded.Contains(f.Entry.Path)).ToList())
            {
                _active.Group.Files.Remove(file.Entry);
                file.PropertyChanged -= File_PropertyChanged;
                _files.Remove(file);
            }
            if (succeeded.Count > 0)
                AppState.Current.Database.RemoveFiles(succeeded);
            _active.Refresh();

            if (_active.Group.Files.Count < 2)
            {
                _groups.Remove(_active);
                _active = null;
                _files.Clear();
                DetailCard.Visibility = Visibility.Collapsed;
                NoSelectionCard.Visibility = Visibility.Visible;
                if (GroupList.SelectedItem == null && _groups.Count > 0) GroupList.SelectedIndex = 0;
            }
            else
            {
                UpdateSelectionState();
            }

            UpdateGroupSummary();
            if (GroupList.SelectedItem == null && _groups.Count > 0) GroupList.SelectedIndex = 0;

            if (report.AllSucceeded)
            {
                AppState.Current.Notify(answer.UseRecycleBin
                    ? $"{succeeded.Count} cop{(succeeded.Count == 1 ? "y" : "ies")} moved to the Recycle Bin. Space frees when it is emptied."
                    : $"{succeeded.Count} cop{(succeeded.Count == 1 ? "y" : "ies")} removed · {Format.Bytes(report.ReclaimedBytes)} reclaimed.");
            }
            else
            {
                AppState.Current.Notify($"{report.Succeeded} removed, {report.Failed} could not be removed. The index keeps any failures.");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error("Duplicate removal failed.", ex.Message);
            AppState.Current.Notify("Removal failed: " + ex.Message);
        }
        finally
        {
            _busy = false;
            DupProgressCard.Visibility = Visibility.Collapsed;
            DeleteSelectedButton.IsEnabled = _files.Any(f => f.IsSelected && f.IsSelectable);
            DeleteAllSafeButton.IsEnabled = _groups.Count > 0;
            UpdateIndexNote();
        }
    }

    private void CancelScan_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        AppState.Current.CancelScan();
    }
}
