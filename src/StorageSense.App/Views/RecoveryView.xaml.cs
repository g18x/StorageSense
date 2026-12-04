using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using StorageSense.App.Dialogs;
using StorageSense.Core;

namespace StorageSense.App.Views;

public partial class RecoveryView : UserControl, IAppPage
{
    private readonly ObservableCollection<RecoveryRecord> _pending = new();
    private readonly ObservableCollection<RecoveryRecord> _history = new();
    private bool _syncing;
    private bool _busy;

    public RecoveryView()
    {
        InitializeComponent();
        PendingList.ItemsSource = _pending;
        HistoryList.ItemsSource = _history;

        var recovery = AppState.Current.Recovery;
        recovery.RecordChanged += OnRecoveryChanged;
        recovery.CatalogChanged += OnCatalogChanged;
        Loaded += async (_, _) => await RefreshAsync();
    }

    public Task ActivateAsync() => RefreshAsync();

    private void OnRecoveryChanged(RecoveryRecord record)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnRecoveryChanged(record));
            return;
        }
        _ = RefreshAsync();
    }

    private void OnCatalogChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(OnCatalogChanged);
            return;
        }
        _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        if (_busy || _syncing) return;
        _syncing = true;
        try
        {
            var state = AppState.Current;
            var settings = state.Settings;
            var records = await Task.Run(() => state.Database.GetRecoveryRecords(500));
            var pending = records
                .Where(r => r.StateValue is RecoveryState.AwaitingConfirmation or RecoveryState.Ready)
                .OrderByDescending(r => r.CreatedUnix)
                .ToList();
            var history = records
                .Where(r => r.StateValue is not (RecoveryState.AwaitingConfirmation or RecoveryState.Ready))
                .Take(200)
                .ToList();

            _pending.Clear();
            foreach (var record in pending) _pending.Add(record);
            _history.Clear();
            foreach (var record in history) _history.Add(record);

            PendingEmptyText.Visibility = _pending.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            HistoryEmptyText.Visibility = _history.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            PendingHeaderText.Text = _pending.Count == 0 ? "" : $"{_pending.Count} ready";
            PendingList.Visibility = _pending.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            HistoryList.Visibility = _history.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

            MasterSwitch.IsChecked = settings.RecoveryEnabled;
            var running = state.Recovery.IsRunning;
            var status = running ? state.Recovery.Status : settings.RecoveryEnabled ? "Starting…" : "Off";
            StatusText.Text = status;
            var scope = settings.MonitorSelectedFoldersOnly
                ? $"{settings.MonitoredFolders.Count} folder{(settings.MonitoredFolders.Count == 1 ? "" : "s")}"
                : "all local drives";
            MasterDetail.Text = running
                ? $"Watching {scope} · {settings.RecoveryModeValue}"
                : settings.RecoveryEnabled
                    ? "The engine is starting."
                    : "Turn the switch on to watch your folders.";
            PageSubtitle.Text = settings.MonitorSelectedFoldersOnly
                ? "Watches the folders you choose, verifies the extracted copy against the archive, and removes only what is safe."
                : "Scans every local drive, verifies the extracted copy against the archive, and removes only what is safe.";
            StatusDot.Fill = (System.Windows.Media.Brush)FindResource(running ? "Brush.Success" : "Brush.TextMuted");
            MasterGlyph.Foreground = (System.Windows.Media.Brush)FindResource(settings.RecoveryEnabled ? "Brush.Accent" : "Brush.TextMuted");
            TrackedText.Text = state.Recovery.TrackedArchives.ToString("N0");
            PendingText.Text = _pending.Count.ToString("N0");
            ReclaimedText.Text = Format.Bytes(state.Database.GetTotalRecoveredBytes());

            ManualMode.IsChecked = settings.RecoveryModeValue == RecoveryMode.Manual;
            ConfirmationMode.IsChecked = settings.RecoveryModeValue == RecoveryMode.Confirmation;
            AutomaticMode.IsChecked = settings.RecoveryModeValue == RecoveryMode.Automatic;

            RecycleSwitch.IsChecked = settings.UseRecycleBin;
            SizeOnlySwitch.IsChecked = settings.AllowSizeOnlyAutoDelete;
            ObservedSwitch.IsChecked = settings.OnlyObservedExtractions;
            NotificationsSwitch.IsChecked = settings.NotificationsEnabled;
            MinSizeBox.Text = settings.MinArchiveSizeMb.ToString();
            SelectSettle(settings.SettleSeconds);

            FolderList.ItemsSource = settings.MonitoredFolders.ToList();
            FolderEmptyText.Visibility = settings.MonitoredFolders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ApplyScopeVisuals(settings);
            if (!ExtensionsBox.IsFocused)
                ExtensionsBox.Text = string.Join(", ", settings.MonitoredExtensions);
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error("Recovery page refresh failed.", ex.Message);
        }
        finally
        {
            _syncing = false;
        }
    }

    private void SelectSettle(int seconds)
    {
        foreach (var item in SettleBox.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag?.ToString() == seconds.ToString())
            {
                SettleBox.SelectedItem = item;
                return;
            }
        }
        SettleBox.SelectedIndex = 1;
    }

    private void ApplyScopeVisuals(AppSettings settings)
    {
        var specific = settings.MonitorSelectedFoldersOnly;
        SpecificFoldersSwitch.IsChecked = specific;
        MonitoredFoldersCard.IsEnabled = specific;
        MonitoredFoldersCard.Opacity = specific ? 1.0 : 0.45;
        ScopeHint.Text = specific
            ? "Only the folders listed below are scanned. Add each location you want watched."
            : "Every ready local drive is scanned. Turn this on to watch only the folders you list below.";
        FolderCardSubtitle.Text = specific
            ? "Extractions in these folders are watched and verified."
            : "All local drives are monitored. Turn the switch above on to use this list.";
        FolderCardSubtitle.ToolTip = specific ? null : "This list is ignored while the scope covers every drive.";
    }

    private async void SpecificFoldersSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        var state = AppState.Current;
        var specific = SpecificFoldersSwitch.IsChecked == true;
        if (specific && state.Settings.MonitoredFolders.Count == 0)
        {
            var downloads = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (Directory.Exists(downloads)) state.Settings.MonitoredFolders.Add(downloads);
        }
        state.Settings.MonitorSelectedFoldersOnly = specific;
        state.ApplyRecoverySettings();
        await RefreshAsync();
        state.Notify(specific
            ? "Auto Delete ZFILES now watches only the folders in the list."
            : "Auto Delete ZFILES now watches every local drive.");
    }

    private async void MasterSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        var state = AppState.Current;
        state.Settings.RecoveryEnabled = MasterSwitch.IsChecked == true;
        state.ApplyRecoverySettings();
        await Task.Delay(220);
        await RefreshAsync();
        state.Notify(state.Settings.RecoveryEnabled
            ? state.Settings.MonitorSelectedFoldersOnly
                ? "Auto Delete ZFILES is on. Watching your selected folders."
                : "Auto Delete ZFILES is on. Watching every local drive."
            : "Auto Delete ZFILES is off. Nothing will be removed automatically.");
    }

    private async void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _syncing || _busy) return;
        var state = AppState.Current;
        var mode = ManualMode.IsChecked == true
            ? RecoveryMode.Manual
            : AutomaticMode.IsChecked == true
                ? RecoveryMode.Automatic
                : RecoveryMode.Confirmation;
        if (state.Settings.RecoveryModeValue == mode) return;
        state.Settings.RecoveryMode = mode.ToString();
        state.ApplyRecoverySettings();
        await RefreshAsync();
        state.Notify(mode switch
        {
            RecoveryMode.Manual => "Manual mode: verified archives are recorded, never removed on their own.",
            RecoveryMode.Automatic => "Fully automatic mode: every safety gate still applies before removal.",
            _ => "Confirmation mode: verified archives wait for your approval."
        });
    }

    private async void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var state = AppState.Current;
        var settings = state.Settings;
        settings.MonitorSelectedFoldersOnly = SpecificFoldersSwitch.IsChecked == true;
        settings.UseRecycleBin = RecycleSwitch.IsChecked == true;
        settings.AllowSizeOnlyAutoDelete = SizeOnlySwitch.IsChecked == true;
        settings.OnlyObservedExtractions = ObservedSwitch.IsChecked == true;
        settings.SequentialExtractionEnabled = SequentialSwitch.IsChecked == true;
        settings.NotificationsEnabled = NotificationsSwitch.IsChecked == true;
        if (int.TryParse(MinSizeBox.Text.Trim(), out var minSize))
            settings.MinArchiveSizeMb = Math.Max(0, minSize);
        if ((SettleBox.SelectedItem as ComboBoxItem)?.Tag is string tag && int.TryParse(tag, out var settle))
            settings.SettleSeconds = settle;

        var extensions = ExtensionsBox.Text
            .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim())
            .Where(x => x.Length > 0)
            .Select(x => x.StartsWith('.') ? x : "." + x)
            .Select(x => x.ToLowerInvariant())
            .Distinct()
            .ToList();
        if (extensions.Count > 0) settings.MonitoredExtensions = extensions;

        state.ApplyRecoverySettings();
        await RefreshAsync();
        state.Notify("Recovery settings saved. The engine applied them immediately.");
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose a folder to monitor for archives",
            Multiselect = false
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var path = PathPolicy.Normalize(dialog.FolderName);
        if (string.IsNullOrWhiteSpace(path)) return;
        var state = AppState.Current;
        if (state.Settings.MonitoredFolders.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            state.Notify("That folder is already monitored.");
            return;
        }
        state.Settings.MonitoredFolders.Add(path);
        state.ApplyRecoverySettings();
        await RefreshAsync();
        state.Notify("Now monitoring " + path);
    }

    private async void RemoveFolder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string path) return;
        var state = AppState.Current;
        state.Settings.MonitoredFolders.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        state.ApplyRecoverySettings();
        await RefreshAsync();
        state.Notify("Stopped monitoring " + path);
    }

    private async void Approve_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if ((sender as FrameworkElement)?.DataContext is not RecoveryRecord record) return;
        var answer = ConfirmDialog.Ask(Window.GetWindow(this),
            "Remove this verified archive?",
            $"{record.ArchiveName} was verified against its extracted copy. The extracted files stay on disk.",
            "Remove archive",
            $"Archive:   {record.ArchivePath}\nExtracted: {record.Destination}\nSize:      {Format.Bytes(record.ArchiveBytes)}\nCheck:     {record.Verification}",
            danger: true);
        if (!answer.Confirmed) return;

        _busy = true;
        try
        {
            var outcome = await AppState.Current.Recovery.ApproveAsync(record.Id, CancellationToken.None);
            if (outcome.Removed)
            {
                AppLogger.Instance.Info("Recovery approved by hand", $"{record.ArchiveName}: {outcome.Message}");
                AppState.Current.Notify(outcome.MovedToRecycleBin
                    ? $"{record.ArchiveName} moved to the Recycle Bin. The extracted copy is untouched."
                    : $"{record.ArchiveName} removed · {Format.Bytes(outcome.RecoveredBytes)} reclaimed.");
            }
            else
            {
                AppState.Current.Notify("Not removed: " + (outcome.BlockReason ?? outcome.Message));
            }
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error("Recovery approval failed.", ex.Message);
            AppState.Current.Notify("Approval failed: " + ex.Message);
        }
        finally
        {
            _busy = false;
            await RefreshAsync();
        }
    }

    private async void Deny_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if ((sender as FrameworkElement)?.DataContext is not RecoveryRecord record) return;
        try
        {
            await AppState.Current.Recovery.DenyAsync(record.Id);
            AppState.Current.Notify($"Kept {record.ArchiveName}. StorageSense will not ask again for this set.");
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error("Recovery deny failed.", ex.Message);
        }
        finally
        {
            await RefreshAsync();
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void OpenActivity_Click(object sender, RoutedEventArgs e) => AppState.Current.NavigateTo("activity");
}
