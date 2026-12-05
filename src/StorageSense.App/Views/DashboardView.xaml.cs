using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using StorageSense.App.Converters;
using StorageSense.App.Dialogs;
using StorageSense.Core;

namespace StorageSense.App.Views;

public sealed class CategoryRow
{
    public string Label { get; init; } = "";
    public long Bytes { get; init; }
    public long Files { get; init; }
    public double Fraction { get; init; }
    public Brush Accent { get; init; } = Brushes.Gray;
}

public partial class DashboardView : UserControl, IAppPage
{
    private bool _loading;
    private bool _activated;
    private bool _elevationPromptOpen;

    public DashboardView()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            if (_activated) return;
            await LoadAsync();
        };
        var state = AppState.Current;
        ElevateToggle.IsChecked = state.IsElevated;
        state.ElevationChanged += OnElevationChanged;
        state.ScanningChanged += UpdateScanningState;
        Unloaded += (_, _) =>
        {
            // The page is cached, so leave subscriptions in place; they are cheap
            // and give a live label when the view is off-screen.
        };
        UpdateScanningState();
    }

    public async Task ActivateAsync()
    {
        _activated = true;
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        if (_loading) return;
        _loading = true;
        RefreshButton.IsEnabled = false;
        try
        {
            var data = await AppState.Current.LoadDashboardAsync();
            Apply(data);
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error("Dashboard refresh failed.", ex.Message);
            AppState.Current.Notify("Dashboard could not refresh: " + ex.Message);
        }
        finally
        {
            _loading = false;
            RefreshButton.IsEnabled = true;
            UpdateScanningState();
        }
    }

    private void Apply(DashboardData data)
    {
        var state = AppState.Current;

        SubtitleText.Text = data.LastScannedUtc is { } scanned
            ? $"Indexed {Format.Count(data.IndexedFiles)} files across {data.IndexedRoots} root{(data.IndexedRoots == 1 ? "" : "s")} · last scan {RelativeTime(scanned)}"
            : "A live picture of this PC. Nothing is estimated.";

        HeroUsed.Text = Format.Bytes(data.TotalUsed);
        HeroCapacity.Text = Format.Bytes(data.TotalCapacity);
        HeroFree.Text = Format.Bytes(data.TotalFree);
        HeroIndexed.Text = Format.Bytes(data.IndexedBytes);
        HeroPercent.Text = data.TotalCapacity > 0 ? $"{data.TotalUsedFraction * 100:0}% used" : "";
        HeroSummary.Text = data.IndexedFiles > 0
            ? $"{Format.Count(data.IndexedFiles)} files indexed. {Format.Bytes(data.TotalFree)} still free across {data.Drives.Count} ready drive{(data.Drives.Count == 1 ? "" : "s")}."
            : $"{Format.Bytes(data.TotalFree)} free across {data.Drives.Count} ready drive{(data.Drives.Count == 1 ? "" : "s")}. Build the index to see what is taking space.";

        var accent = (Brush)FindResource("Brush.Accent");
        HeroDonut.Segments = data.TotalCapacity > 0
            ? new[]
            {
                new Controls.DonutSlice { Fraction = data.TotalUsedFraction, Fill = accent }
            }
            : Array.Empty<Controls.DonutSlice>();
        HeroDriveBars.ItemsSource = data.Drives;

        KpiFiles.Text = data.IndexedFiles > 0 ? Format.Count(data.IndexedFiles) : "—";
        KpiFilesDetail.Text = data.IndexedRoots > 0
            ? $"{data.IndexedRoots} indexed root{(data.IndexedRoots == 1 ? "" : "s")}"
            : "Run a scan to start";
        KpiIndexed.Text = data.IndexedBytes > 0 ? Format.Bytes(data.IndexedBytes) : "—";
        KpiIndexedDetail.Text = data.IndexedDirectories > 0
            ? $"{Format.Count(data.IndexedDirectories)} folders mapped"
            : "Local database only";
        KpiFree.Text = Format.Bytes(data.TotalFree);
        KpiFreeDetail.Text = $"{data.Drives.Count} ready drive{(data.Drives.Count == 1 ? "" : "s")}";
        KpiRecovered.Text = Format.Bytes(data.RecoveredBytes);
        KpiRecoveredDetail.Text = data.RecoveryPending > 0
            ? $"{data.RecoveryPending} awaiting approval"
            : "Verified removals only";

        var running = state.Recovery.IsRunning;
        RecoveryStateText.Text = running ? state.Recovery.Status : "Auto Delete off";
        RecoveredValue.Text = Format.Bytes(data.RecoveredBytes);
        RecoveryDetail.Text = data.RecoveryPending > 0
            ? $"{data.RecoveryPending} archive{(data.RecoveryPending == 1 ? "" : "s")} verified and waiting for your approval."
            : data.RecoveredBytes > 0
                ? "Archive space returned after extraction was verified."
                : "No verified removals yet. Turn on Auto Delete ZFILES to watch for extracted archives.";

        var categories = data.Categories.Where(c => c.Bytes > 0).OrderByDescending(c => c.Bytes).ToList();
        var total = categories.Sum(c => c.Bytes);
        CategoryList.ItemsSource = categories.Select(c => new CategoryRow
        {
            Label = FileCategories.Label(c.Category),
            Bytes = c.Bytes,
            Files = c.Files,
            Fraction = total <= 0 ? 0 : (double)c.Bytes / total,
            Accent = BrushLookup.FromHex(FileCategories.Accent(c.Category))
        }).ToList();
        CategoryTotal.Text = total > 0 ? Format.Bytes(total) : "";
        CategoryEmpty.Visibility = categories.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        DriveList.ItemsSource = data.Drives;
        LargestFilesList.ItemsSource = data.LargestFiles;
        RecentFilesList.ItemsSource = data.RecentFiles;
        LargestFoldersList.ItemsSource = data.LargestDirectories;
        RecentCount.Text = data.RecentFiles.Count > 0 ? "newest first" : "";
        LargestFilesEmpty.Visibility = data.LargestFiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RecentEmpty.Visibility = data.RecentFiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FoldersEmpty.Visibility = data.LargestDirectories.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        EmptyIndexCard.Visibility = data.IndexedFiles == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string RelativeTime(DateTime utc)
    {
        var local = utc.Kind == DateTimeKind.Utc ? utc.ToLocalTime() : utc;
        var delta = DateTime.Now - local;
        if (delta.TotalMinutes < 2) return "just now";
        if (delta.TotalMinutes < 60) return $"{(int)delta.TotalMinutes} minutes ago";
        if (delta.TotalHours < 24) return $"{(int)delta.TotalHours} hours ago";
        if (delta.TotalDays < 2) return "yesterday";
        return local.ToString("d MMM, HH:mm");
    }

    private void UpdateScanningState()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(UpdateScanningState);
            return;
        }
        var scanning = AppState.Current.IsScanning;
        ScanButtonLabel.Text = scanning ? "Cancel scan" : "Scan now";
        if (!scanning)
        {
            ScanCard.Visibility = Visibility.Collapsed;
            ScanBar.IsIndeterminate = false;
        }
        else
        {
            ScanCard.Visibility = Visibility.Visible;
            ScanBar.IsIndeterminate = true;
            ScanPhaseText.Text = "Indexing in background…";
        }
    }

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        var state = AppState.Current;
        if (state.IsScanning)
        {
            state.CancelScan();
            return;
        }

        ScanCard.Visibility = Visibility.Visible;
        ScanPhaseText.Text = "Preparing scan…";
        ScanCountText.Text = "";
        ScanPathText.Text = state.ShortScanRoots();
        ScanBar.IsIndeterminate = true;
        ScanButtonLabel.Text = "Cancel scan";

        var progress = new Progress<ScanProgress>(p =>
        {
            ScanPhaseText.Text = p.Phase switch
            {
                ScanPhase.Preparing => "Preparing scan…",
                ScanPhase.Enumerating => "Indexing files…",
                ScanPhase.Saving => "Writing the local index…",
                ScanPhase.Completed => "Scan complete",
                ScanPhase.Cancelled => "Scan cancelled",
                ScanPhase.Failed => "Scan failed",
                _ => p.Phase.ToString()
            };
            ScanCountText.Text = $"{Format.Count(p.FilesSeen)} files · {Format.Bytes(p.BytesSeen)}";
            ScanPathText.Text = p.CurrentPath;
        });

        var result = await state.RunScanAsync(progress, CancellationToken.None);
        if (result is not null)
        {
            state.Notify($"Index updated: {Format.Count(result.Files)} files, {Format.Bytes(result.Bytes)} across {result.Roots.Count} root{(result.Roots.Count == 1 ? "" : "s")}.");
        }
        ScanCard.Visibility = Visibility.Collapsed;
        ScanButtonLabel.Text = "Scan now";
        await LoadAsync();
    }

    private void CancelScan_Click(object sender, RoutedEventArgs e) => AppState.Current.CancelScan();

    private void ElevateToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_elevationPromptOpen) return;
        var state = AppState.Current;

        // Turning it off never needs a prompt: de-escalation is always allowed.
        if (ElevateToggle.IsChecked != true)
        {
            state.DisableElevation();
            state.Notify("Elevated mode off. Protected system paths are refused again.");
            return;
        }

        _elevationPromptOpen = true;
        try
        {
            var owner = Window.GetWindow(this);

            // The pill follows the armed state, never the click: nothing reads
            // "Elevated" until the password has actually landed.
            ElevateToggle.IsChecked = state.IsElevated;

            var answer = ConfirmDialog.Ask(
                owner,
                "Elevate permissions?",
                "Elevated mode removes every protection check in StorageSense. While it is on, this app will let you delete anything on this PC — Windows, Program Files, drivers, your own documents — with no location refused. Deletions are permanent unless the Recycle Bin option is on.",
                "Continue to password",
                detail: "It turns off when you switch the toggle off, lock the workspace, or close StorageSense.");

            if (!answer.Confirmed)
            {
                return;
            }

            var prompt = new LockWindow(
                createMode: false,
                caption: "Confirm your password",
                subtitle: "Elevated mode is about to arm. Enter your StorageSense password to prove it is you.",
                primaryLabel: "Arm elevated mode")
            {
                Owner = owner is { IsVisible: true } ? owner : null
            };

            if (prompt.ShowDialog() != true)
            {
                state.Notify("Elevation cancelled. Nothing changed.");
                return;
            }

            state.EnableElevation();
            state.Notify("Elevated. Every protected path is deletable until you turn this off.");
        }
        finally
        {
            _elevationPromptOpen = false;
        }
    }

    private void OnElevationChanged()
    {
        var elevated = AppState.Current.IsElevated;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => SyncElevation(elevated));
            return;
        }
        SyncElevation(elevated);
    }

    private void SyncElevation(bool elevated)
    {
        if (ElevateToggle.IsChecked != elevated) ElevateToggle.IsChecked = elevated;
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadAsync();

    private void OpenDuplicates_Click(object sender, RoutedEventArgs e) => AppState.Current.NavigateTo("duplicates");

    private void OpenRecovery_Click(object sender, RoutedEventArgs e) => AppState.Current.NavigateTo("recovery");

    private void OpenExplorer_Click(object sender, RoutedEventArgs e) => AppState.Current.NavigateTo("explorer");

    private void FileRow_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not FileEntry entry) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{entry.Path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppState.Current.Notify("Could not open Explorer: " + ex.Message);
        }
    }

    private void FolderRow_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DirectoryRow row) return;
        try
        {
            if (Directory.Exists(row.Path))
                Process.Start(new ProcessStartInfo("explorer.exe", row.Path) { UseShellExecute = true });
            else
                AppState.Current.Notify("That folder is no longer on disk.");
        }
        catch (Exception ex)
        {
            AppState.Current.Notify("Could not open that folder: " + ex.Message);
        }
    }
}
