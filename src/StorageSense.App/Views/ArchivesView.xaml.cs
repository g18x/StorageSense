using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using StorageSense.App.Converters;
using StorageSense.App.Dialogs;
using StorageSense.Core;

namespace StorageSense.App.Views;

public sealed class ArchiveRow : INotifyPropertyChanged
{
    public required ArchiveSet Set { get; init; }
    public string Name => Set.DisplayName;
    public string Path => Set.FirstVolumePath;
    public long Size => Set.TotalBytes;
    public string Subtitle =>
        $"{FormatLabel} · {Set.Volumes.Count} volume{(Set.Volumes.Count == 1 ? "" : "s")} · {ShortFolder}";
    public string ShortFolder => System.IO.Path.GetFileName(Set.DirectoryPath.TrimEnd('\\'));
    public string FormatLabel => Set.Format switch
    {
        ArchiveFormat.Rar => "RAR",
        ArchiveFormat.Rar5 => "RAR5",
        ArchiveFormat.SevenZip => "7Z",
        ArchiveFormat.Zip => "ZIP",
        ArchiveFormat.GZip => "GZ",
        ArchiveFormat.BZip2 => "BZ2",
        ArchiveFormat.Xz => "XZ",
        ArchiveFormat.Tar => "TAR",
        ArchiveFormat.Cab => "CAB",
        _ => Set.Extension.TrimStart('.').ToUpperInvariant()
    };
    public string VolumeLine => string.Join("\n", Set.Volumes);
    public ArchiveInspection? Inspection { get; private set; }
    public string StatusText { get; private set; } = "Not inspected";
    public Brush StatusBrush => StatusBrushConverter.BrushFor(StatusText);

    public void BeginInspection() => SetStatus("Inspecting…");

    public void ApplyInspection(ArchiveInspection inspection)
    {
        Inspection = inspection;
        SetStatus(inspection.Status.ToString());
    }

    public void SetStatus(string status)
    {
        StatusText = status;
        Raise(nameof(StatusText));
        Raise(nameof(StatusBrush));
    }

    public void NotifyChanged()
    {
        Raise(nameof(Size));
        Raise(nameof(Subtitle));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public partial class ArchivesView : UserControl, IAppPage
{
    private readonly ObservableCollection<ArchiveRow> _all = new();
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _inspectCts;
    private bool _scanning;
    private bool _busy;
    private ArchiveRow? _selected;

    public ArchivesView()
    {
        InitializeComponent();
        UpdateRootsLabel();
        UpdateToolsLabel();
    }

    public Task ActivateAsync()
    {
        UpdateRootsLabel();
        UpdateToolsLabel();
        UpdateStats();
        return Task.CompletedTask;
    }

    private void UpdateToolsLabel()
    {
        var tools = AppState.Current.Tools;
        ArchiveToolsText.Text = tools.WinRarInstalled
            ? $"{tools.StatusText}{(tools.SevenZipInstalled ? " · 7-Zip available" : "")}"
            : tools.SevenZipInstalled
                ? "ZIP + 7-Zip engines available · WinRAR not detected"
                : "ZIP engine available · WinRAR not detected";
        ArchiveToolsText.ToolTip = ArchiveToolsText.Text;
    }

    private void UpdateRootsLabel()
    {
        var settings = AppState.Current.Settings;
        var roots = settings.MonitoredFolders.Where(Directory.Exists).ToList();
        if (roots.Count == 0)
        {
            roots = settings.ScanRoots
                .Where(r => Directory.Exists(r) && !string.Equals(r.TrimEnd('\\'), Path.GetPathRoot(r)?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        ArchiveRootsText.Text = roots.Count == 0
            ? "No monitored folders. Add one in Settings, then scan."
            : (_scanning ? "Scanning " : "Scope · ") + string.Join("  ·  ", roots.Select(r => r.TrimEnd('\\')));
        ArchiveRootsText.ToolTip = ArchiveRootsText.Text;
    }

    private async void ScanArchives_Click(object sender, RoutedEventArgs e)
    {
        if (_scanning)
        {
            _scanCts?.Cancel();
            return;
        }

        var state = AppState.Current;
        var roots = state.Settings.MonitoredFolders.Where(Directory.Exists).ToList();
        if (roots.Count == 0)
        {
            roots = state.Settings.ScanRoots
                .Where(r => Directory.Exists(r) && !string.Equals(r.TrimEnd('\\'), Path.GetPathRoot(r)?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        if (roots.Count == 0)
        {
            state.Notify("No archive scan folders are configured. Add a folder in Settings.");
            state.NavigateTo("settings");
            return;
        }

        _scanning = true;
        ScanArchivesLabel.Text = "Cancel scan";
        ArchProgressCard.Visibility = Visibility.Visible;
        ArchPhaseText.Text = "Discovering archive sets…";
        ArchCountText.Text = "";
        ArchPathText.Text = "";
        ArchBar.IsIndeterminate = true;
        _scanCts = new CancellationTokenSource();
        try
        {
            var extensions = new HashSet<string>(state.Settings.MonitoredExtensions, StringComparer.OrdinalIgnoreCase);
            foreach (var ext in new[] { ".rar", ".zip", ".7z", ".r00", ".part1", ".001" })
                extensions.Add(ext);
            var progress = new Progress<ArchiveScanProgress>(p =>
            {
                ArchPhaseText.Text = string.IsNullOrWhiteSpace(p.Phase) ? "Scanning…" : p.Phase;
                ArchCountText.Text = $"{p.FilesScanned:N0} files · {p.ArchivesFound:N0} archives";
                ArchPathText.Text = p.CurrentPath;
            });
            var sets = await state.ArchiveScanner.DiscoverAsync(roots, extensions, progress, _scanCts.Token);
            _all.Clear();
            _selected = null;
            ArchiveDetailCard.Visibility = Visibility.Collapsed;
            ArchiveEmptyCard.Visibility = Visibility.Visible;
            foreach (var set in sets.OrderByDescending(s => s.TotalBytes))
                _all.Add(new ArchiveRow { Set = set });
            ApplyFilter(selectFirst: true);
            UpdateStats();
            state.Notify(sets.Count == 0
                ? "No archive sets found in the monitored folders."
                : $"Found {sets.Count:N0} archive set{(sets.Count == 1 ? "" : "s")} using {Format.Bytes(sets.Sum(s => s.TotalBytes))}.");
        }
        catch (OperationCanceledException)
        {
            state.Notify("Archive scan cancelled.");
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error("Archive discovery failed.", ex.Message);
            state.Notify("Archive scan failed: " + ex.Message);
        }
        finally
        {
            _scanning = false;
            _scanCts?.Dispose();
            _scanCts = null;
            ScanArchivesLabel.Text = "Scan archives";
            ArchProgressCard.Visibility = Visibility.Collapsed;
            ArchBar.IsIndeterminate = false;
            UpdateRootsLabel();
            UpdateStats();
        }
    }

    private void ApplyFilter(bool selectFirst)
    {
        var keep = _selected;
        var filter = (FilterBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
        var rows = filter switch
        {
            "ready" => _all.Where(r => r.Inspection?.CanRemoveArchive == true && File.Exists(r.Path)).ToList(),
            "extracted" => _all.Where(r => r.Inspection?.Status == ExtractionStatus.Extracted).ToList(),
            "issues" => _all.Where(r => r.Inspection is { } i &&
                i.Status is ExtractionStatus.Partial or ExtractionStatus.Modified or ExtractionStatus.IncompleteSet
                    or ExtractionStatus.Error or ExtractionStatus.PasswordProtected or ExtractionStatus.Unverifiable).ToList(),
            _ => _all.ToList()
        };
        ArchiveList.ItemsSource = rows;
        ArchiveCountText.Text = rows.Count == 0
            ? "No matches"
            : $"{rows.Count:N0} of {_all.Count:N0}";
        ArchivesEmptyPanel.Visibility = _all.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var target = keep is not null && rows.Contains(keep) ? keep : (selectFirst ? rows.FirstOrDefault() : null);
        ArchiveList.SelectedItem = target;
        if (target is null) ClearDetail();
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyFilter(selectFirst: true);
    }

    private void UpdateStats()
    {
        StatSets.Text = _all.Count == 0 ? "—" : _all.Count.ToString("N0");
        StatSize.Text = _all.Count == 0 ? "—" : Format.Bytes(_all.Sum(r => r.Size));
        var multi = _all.Count(r => r.Set.IsMultiVolume);
        StatVolumes.Text = _all.Count == 0 ? "—" : multi.ToString("N0");
        var ready = _all.Count(r => r.Inspection?.CanRemoveArchive == true && File.Exists(r.Path));
        StatReady.Text = ready == 0 ? "—" : ready.ToString("N0");
    }

    private async void ArchiveList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ArchiveList.SelectedItem is not ArchiveRow row)
        {
            ClearDetail();
            return;
        }
        _selected = row;
        ShowDetail(row);
        await InspectAsync(row, deep: DeepVerifyBox.IsChecked == true);
    }

    private void ClearDetail()
    {
        _selected = null;
        ArchiveDetailCard.Visibility = Visibility.Collapsed;
        ArchiveEmptyCard.Visibility = Visibility.Visible;
    }

    private void ShowDetail(ArchiveRow row)
    {
        ArchiveEmptyCard.Visibility = Visibility.Collapsed;
        ArchiveDetailCard.Visibility = Visibility.Visible;
        DetailName.Text = row.Name;
        DetailPath.Text = row.Path;
        DetailFormat.Text = row.FormatLabel;
        DetailSize.Text = Format.Bytes(row.Size);
        DetailVolumes.Text = row.Set.Volumes.Count.ToString();
        DetailFolder.Text = "Not located yet.";
        DetailVolumeList.Text = row.VolumeLine;
        DetailStatus.Text = "Not inspected";
        DetailStatusDot.Fill = (Brush)FindResource("Brush.TextMuted");
        DetailSummary.Text = "Inspecting the extracted copy now.";
        DetailEntries.Text = "";
        DetailVerification.Text = "—";
        DetailExtracted.Text = "—";
        RemoveArchiveButton.IsEnabled = false;
        RemoveFolderButton.IsEnabled = false;
        ExtractSequentialButton.IsEnabled = false;
        ActionHint.Text = "Verifying archive contents…";
        InspectBar.Visibility = Visibility.Collapsed;
        InspectText.Visibility = Visibility.Collapsed;
        OpenExtractedButton.IsEnabled = false;
        ApplyInspectionToDetail(row);
    }

    private async Task InspectAsync(ArchiveRow row, bool deep)
    {
        _inspectCts?.Cancel();
        _inspectCts?.Dispose();
        _inspectCts = new CancellationTokenSource();
        var token = _inspectCts.Token;
        var state = AppState.Current;
        row.BeginInspection();
        InspectBar.Visibility = Visibility.Visible;
        InspectText.Visibility = Visibility.Visible;
        InspectText.Text = deep ? "Verifying extracted files with CRC checks…" : "Locating the extracted folder…";
        DetailStatus.Text = "Inspecting…";
        try
        {
            var inspection = await state.ArchiveInspector.InspectAsync(row.Set, deep, null, null, token);
            if (token.IsCancellationRequested || !ReferenceEquals(_selected, row)) return;
            row.ApplyInspection(inspection);
            ApplyInspectionToDetail(row);
            UpdateStats();
            if (ArchiveList.SelectedItem == row) ApplyFilter(selectFirst: false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            row.SetStatus("Error");
            AppLogger.Instance.Warn("Archive inspection failed: " + row.Name, ex.Message);
            if (ArchiveList.SelectedItem == row)
            {
                DetailStatus.Text = "Inspection failed";
                DetailSummary.Text = ex.Message;
                DetailStatusDot.Fill = (Brush)FindResource("Brush.Danger");
            }
        }
        finally
        {
            if (ReferenceEquals(_selected, row))
            {
                InspectBar.Visibility = Visibility.Collapsed;
                InspectText.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void ApplyInspectionToDetail(ArchiveRow row)
    {
        var inspection = row.Inspection;
        var status = inspection?.Status ?? ExtractionStatus.Unknown;
        DetailStatus.Text = status switch
        {
            ExtractionStatus.Unknown => "Not inspected",
            ExtractionStatus.Extracted => "Verified extraction",
            ExtractionStatus.NotExtracted => "No extracted copy",
            ExtractionStatus.Partial => "Partial extraction",
            ExtractionStatus.Modified => "Contents changed",
            ExtractionStatus.PasswordProtected => "Password protected",
            ExtractionStatus.IncompleteSet => "Volume set incomplete",
            ExtractionStatus.Unverifiable => "Cannot verify",
            ExtractionStatus.Error => "Inspection error",
            ExtractionStatus.Extracting => "Currently extracting",
            _ => status.ToString()
        };
        var statusBrush = StatusBrushConverter.BrushFor(status.ToString());
        DetailStatusDot.Fill = statusBrush;
        DetailStatus.Foreground = statusBrush;
        DetailSummary.Text = inspection?.Summary ?? "No inspection results yet.";
        DetailVerification.Text = inspection?.Level switch
        {
            VerificationLevel.Checksums => "CRC exact",
            VerificationLevel.Sizes => "Sizes only",
            VerificationLevel.NamesOnly => "Names only",
            VerificationLevel.Failed => "Failed",
            _ => "—"
        };
        DetailExtracted.Text = inspection is { ExtractedBytes: > 0 } ? Format.Bytes(inspection.ExtractedBytes) : "—";
        DetailEntries.Text = inspection is { EntriesTotal: > 0 }
            ? $"{inspection.EntriesPresent:N0} of {inspection.EntriesTotal:N0} files"
            : "";
        DetailFolder.Text = inspection?.ExtractedFolder is { } folder ? folder : "Not located.";

        var sizeOnly = inspection?.Level == VerificationLevel.Sizes;
        var allowSizeOnly = AppState.Current.Settings.AllowSizeOnlyAutoDelete;
        var canRemoveArchive = inspection?.CanRemoveArchive == true && File.Exists(row.Path) && (!sizeOnly || allowSizeOnly);
        RemoveArchiveButton.IsEnabled = canRemoveArchive && !_busy;
        RemoveFolderButton.IsEnabled = inspection is { Status: ExtractionStatus.Extracted } &&
                                        inspection.ExtractedFolder is { } f && Directory.Exists(f) && !_busy;
        OpenExtractedButton.IsEnabled = !string.IsNullOrWhiteSpace(inspection?.ExtractedFolder) &&
                                        Directory.Exists(inspection!.ExtractedFolder);
        ActionHint.Text = BuildActionHint(inspection, allowSizeOnly);
        DetailSafety.Text = BuildSafetyText(inspection, allowSizeOnly);
        var danger = status is ExtractionStatus.Modified or ExtractionStatus.Partial or ExtractionStatus.IncompleteSet
            or ExtractionStatus.Error or ExtractionStatus.Unverifiable;
        var warning = status is ExtractionStatus.PasswordProtected or ExtractionStatus.Extracting;
        DetailSafetyCard.Background = (Brush)FindResource(danger ? "Brush.DangerSoft" : warning ? "Brush.WarningSoft" : "Brush.AccentGhost");
    }

    private static string BuildActionHint(ArchiveInspection? inspection, bool allowSizeOnly)
    {
        if (inspection is null) return "Inspect the archive first.";
        return inspection.Status switch
        {
            ExtractionStatus.Extracted when inspection.Level == VerificationLevel.Checksums =>
                "Contents verified against the archive's CRC values. The archive can be removed; the extracted folder stays.",
            ExtractionStatus.Extracted when inspection.Level == VerificationLevel.Sizes && allowSizeOnly =>
                "Encrypted content — verified by name and size only. Size-only removal is enabled in Settings.",
            ExtractionStatus.Extracted when inspection.Level == VerificationLevel.Sizes =>
                "Encrypted content — only names and sizes can be checked. Enable size-only removal in Settings to allow it.",
            ExtractionStatus.Extracted => "The extracted copy is verified, but this archive is protected from removal.",
            ExtractionStatus.Partial => "Extraction is incomplete. Nothing will be removed.",
            ExtractionStatus.Modified => "Extracted files no longer match the archive. Nothing will be removed.",
            ExtractionStatus.IncompleteSet => "The split volume set is incomplete. Nothing will be removed.",
            ExtractionStatus.PasswordProtected => "Header-encrypted archive. The contents cannot be verified, so it is never removed automatically.",
            ExtractionStatus.NotExtracted => "No extracted copy was found. Nothing will be removed.",
            _ => "The archive is not in a removable state."
        };
    }

    private static string BuildSafetyText(ArchiveInspection? inspection, bool allowSizeOnly)
    {
        if (inspection is null)
            return "StorageSense compares the extracted folder against the archive's own file list before offering removal.";
        return inspection.Status switch
        {
            ExtractionStatus.Extracted when inspection.Level == VerificationLevel.Checksums =>
                $"Verified {inspection.EntriesExact:N0} file(s) by CRC over {Format.Bytes(inspection.ExtractedBytes)}. Removing the archive keeps the extracted copy untouched.",
            ExtractionStatus.Extracted when inspection.Level == VerificationLevel.Sizes =>
                allowSizeOnly
                    ? "This archive encrypts file contents, so CRC comparison is impossible. Verification is limited to file names and sizes. You enabled size-only removal."
                    : "This archive encrypts file contents, so CRC comparison is impossible. Size-only removal is disabled in Settings.",
            ExtractionStatus.Extracted =>
                "The extraction matched, but this is a protected system location. Removal is blocked.",
            ExtractionStatus.Partial =>
                $"Only {inspection.EntriesPresent:N0} of {inspection.EntriesTotal:N0} archive entries were found. The extracted copy may still be needed.",
            ExtractionStatus.Modified =>
                "At least one extracted file differs from the archive (size or CRC). It may have been edited or replaced.",
            ExtractionStatus.IncompleteSet =>
                "One or more volumes are missing. StorageSense does not remove incomplete sets.",
            ExtractionStatus.PasswordProtected =>
                "The archive headers are encrypted, so entries cannot be listed. It is never removed automatically.",
            _ => inspection.Summary
        };
    }

    private void DeepVerify_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not null) _ = InspectAsync(_selected, deep: DeepVerifyBox.IsChecked == true);
    }

    private void Reveal_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_selected.Path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppState.Current.Notify("Could not open Explorer: " + ex.Message);
        }
    }

    private void OpenExtracted_Click(object sender, RoutedEventArgs e)
    {
        var folder = _selected?.Inspection?.ExtractedFolder;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", folder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppState.Current.Notify("Could not open that folder: " + ex.Message);
        }
    }

    private async void RemoveArchive_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _selected is not { Inspection: { } inspection } row) return;
        if (!inspection.CanRemoveArchive) return;
        var allowSizeOnly = AppState.Current.Settings.AllowSizeOnlyAutoDelete;
        if (inspection.Level == VerificationLevel.Sizes && !allowSizeOnly)
        {
            AppState.Current.Notify("This archive can only be verified by size. Enable size-only removal in Settings first.");
            return;
        }

        var detail = string.Join("\n", row.Set.Volumes);
        var answer = ConfirmDialog.Ask(Window.GetWindow(this),
            "Remove this verified archive?",
            $"The extracted copy stays on disk. The archive set uses {Format.Bytes(row.Size)} across {row.Set.Volumes.Count} volume{(row.Set.Volumes.Count == 1 ? "" : "s")}.",
            "Remove archive",
            detail + (string.IsNullOrWhiteSpace(inspection.ExtractedFolder) ? "" : "\n\nKept: " + inspection.ExtractedFolder),
            danger: true,
            showRecycleOption: true,
            recycleDefault: AppState.Current.Settings.UseRecycleBin);
        if (!answer.Confirmed) return;

        _busy = true;
        RemoveArchiveButton.IsEnabled = false;
        RemoveFolderButton.IsEnabled = false;
        ExtractSequentialButton.IsEnabled = false;
        InspectBar.Visibility = Visibility.Visible;
        InspectText.Visibility = Visibility.Visible;
        InspectText.Text = "Re-checking files, volumes and locks before removal…";
        try
        {
            var outcome = await AppState.Current.Recovery.RemoveInspectionAsync(
                inspection, allowSizeOnly, answer.UseRecycleBin, CancellationToken.None);
            if (outcome.Removed)
            {
                AppLogger.Instance.Info("Archive removed from Archives page", $"{row.Name} → {outcome.Message}");
                _all.Remove(row);
                _selected = null;
                ApplyFilter(selectFirst: true);
                UpdateStats();
                AppState.Current.Notify(outcome.Report?.UsedRecycleBin == true
                    ? $"{row.Name} moved to the Recycle Bin. Space frees when it is emptied."
                    : $"{row.Name} removed · {Format.Bytes(outcome.RecoveredBytes)} reclaimed.");
            }
            else
            {
                AppState.Current.Notify("Not removed: " + (outcome.BlockReason ?? outcome.Message));
                await InspectAsync(row, DeepVerifyBox.IsChecked == true);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error("Archive removal failed.", ex.Message);
            AppState.Current.Notify("Archive removal failed: " + ex.Message);
        }
        finally
        {
            _busy = false;
            InspectBar.Visibility = Visibility.Collapsed;
            InspectText.Visibility = Visibility.Collapsed;
            if (_selected is not null) ApplyInspectionToDetail(_selected);
            UpdateStats();
        }
    }

    private async void RemoveFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _selected is not { Inspection: { } inspection } row) return;
        if (inspection.Status != ExtractionStatus.Extracted || string.IsNullOrWhiteSpace(inspection.ExtractedFolder)) return;
        var answer = ConfirmDialog.Ask(Window.GetWindow(this),
            "Remove the extracted copy?",
            "The archive stays. Only the verified extracted folder is removed. Files you added to that folder are detected and will block the operation.",
            "Remove extracted copy",
            inspection.ExtractedFolder,
            danger: true,
            showRecycleOption: true,
            recycleDefault: AppState.Current.Settings.UseRecycleBin);
        if (!answer.Confirmed) return;

        _busy = true;
        RemoveFolderButton.IsEnabled = false;
        RemoveArchiveButton.IsEnabled = false;
        InspectBar.Visibility = Visibility.Visible;
        InspectText.Visibility = Visibility.Visible;
        InspectText.Text = "Checking the extracted folder for extra files and locks…";
        try
        {
            var result = await ExtractedCopyRemover.RemoveAsync(inspection, answer.UseRecycleBin, CancellationToken.None);
            if (result.Removed)
            {
                AppLogger.Instance.Info("Extracted copy removed", $"{row.Name}: {result.Message}");
                row.SetStatus("Extracted copy removed");
                row.Inspection!.ExtractedFolder = null;
                row.Inspection.Status = ExtractionStatus.NotExtracted;
                row.Inspection.Summary = "The extracted copy was removed at your request. The archive is intact.";
                ApplyInspectionToDetail(row);
                UpdateStats();
                AppState.Current.Notify(answer.UseRecycleBin
                    ? "Extracted copy moved to the Recycle Bin."
                    : $"Extracted copy removed · {Format.Bytes(result.Bytes)} reclaimed.");
            }
            else
            {
                AppState.Current.Notify("Extracted copy not removed: " + result.Message);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error("Extracted copy removal failed.", ex.Message);
            AppState.Current.Notify("Removal failed: " + ex.Message);
        }
        finally
        {
            _busy = false;
            InspectBar.Visibility = Visibility.Collapsed;
            InspectText.Visibility = Visibility.Collapsed;
            if (_selected is not null) ApplyInspectionToDetail(_selected);
            UpdateStats();
        }
    }

    private async void ExtractSequential_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _selected is not { Inspection: { } inspection } row) return;
        if (inspection.Listing is null || inspection.Listing.Entries.Count == 0)
        {
            AppState.Current.Notify("Scan and inspect the archive before sequential extraction.");
            return;
        }

        var defaultDest = System.IO.Path.Combine(
            System.IO.Path.GetDirectoryName(row.Set.FirstVolumePath) ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            System.IO.Path.GetFileNameWithoutExtension(row.Name));
        using var picker = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Choose where to extract files sequentially",
            SelectedPath = defaultDest,
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true
        };
        if (picker.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

        var answer = ConfirmDialog.Ask(Window.GetWindow(this),
            "Extract sequentially?",
            "Files are extracted one at a time and each file is verified before the next starts. The source archive is removed only after every file is verified. For solid archives, per-entry compressed data cannot be removed during extraction; the archive is kept until full verification completes.",
            "Extract and verify",
            $"Archive: {row.Name}\nDestination: {picker.SelectedPath}\nEntries: {inspection.Listing.Entries.Count:N0}",
            danger: false,
            showRecycleOption: true,
            recycleDefault: AppState.Current.Settings.UseRecycleBin);
        if (!answer.Confirmed) return;

        _busy = true;
        RemoveArchiveButton.IsEnabled = false;
        RemoveFolderButton.IsEnabled = false;
        ExtractSequentialButton.IsEnabled = false;
        InspectBar.Visibility = Visibility.Visible;
        InspectText.Visibility = Visibility.Visible;
        InspectText.Text = "Extracting sequentially...";
        try
        {
            var progress = new Progress<SequentialExtractionProgress>(p =>
            {
                InspectText.Text = $"{p.Phase}: {p.EntriesDone:N0}/{p.EntriesTotal:N0} - {p.CurrentEntry}";
            });
            var result = await SequentialExtractor.ExtractAsync(
                inspection,
                picker.SelectedPath,
                deleteArchiveAfterVerified: true,
                useRecycleBin: answer.UseRecycleBin,
                progress,
                CancellationToken.None);

            AppLogger.Instance.Info("Sequential extraction", result.Message);
            AppState.Current.Notify(result.Message);
            if (result.ArchiveDeleted)
            {
                _all.Remove(row);
                _selected = null;
                ApplyFilter(selectFirst: true);
                UpdateStats();
            }
            else
            {
                await InspectAsync(row, DeepVerifyBox.IsChecked == true);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error("Sequential extraction failed.", ex.Message);
            AppState.Current.Notify("Sequential extraction failed: " + ex.Message);
        }
        finally
        {
            _busy = false;
            InspectBar.Visibility = Visibility.Collapsed;
            InspectText.Visibility = Visibility.Collapsed;
            if (_selected is not null) ApplyInspectionToDetail(_selected);
            UpdateStats();
        }
    }

    private void CancelScan_Click(object sender, RoutedEventArgs e)
    {
        _scanCts?.Cancel();
    }
}
