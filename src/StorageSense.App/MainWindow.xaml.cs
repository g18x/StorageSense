using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using System.Windows.Threading;
using StorageSense.App.Views;
using StorageSense.Core;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace StorageSense.App;

public partial class MainWindow : Window
{
    private readonly Dictionary<string, UserControl> _pages = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _toastTimer;
    private string _currentPage = "dashboard";
    private bool _syncingNav;
    private bool _fullscreen;
    private IntPtr _hwnd;
    private WindowState _restoreState = WindowState.Normal;
    private Rect _restoreBounds;
    private Forms.NotifyIcon? _tray;
    private Forms.ToolStripMenuItem? _trayRecoveryItem;

    public MainWindow()
    {
        InitializeComponent();
        SetVersionLabel();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.2) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            HideToast();
        };

        var state = AppState.Current;
        state.ToastRequested += ShowToast;
        state.NavigateRequested += OnNavigateRequested;
        state.ScanningChanged += UpdateChrome;
        state.ScanProgressChanged += OnScanProgress;
        state.DashboardChanged += OnDashboardChanged;
        state.ToolsChanged += UpdateChrome;
        state.RecoveryChanged += OnRecoveryChanged;
        state.RecoveryCatalogChanged += UpdateRecoveryBadge;

        SourceInitialized += (_, _) => _hwnd = new WindowInteropHelper(this).Handle;
        Loaded += OnLoaded;
        Closed += OnClosed;
        StateChanged += (_, _) => OnWindowStateChanged();
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private void SetVersionLabel()
    {
        var version = typeof(MainWindow).Assembly.GetName().Version;
        SidebarVersionText.Text = version is null
            ? "local only · no telemetry"
            : $"v{version.Major}.{version.Minor}.{version.Build} · local only · no telemetry";
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        CreateTrayIcon();
        EnterFullscreen();
        Opacity = 0;
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        Navigate("dashboard", animate: false);
        UpdateChrome();
        UpdateSidebarMetrics();
        UpdateRecoveryBadge();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        var state = AppState.Current;
        state.ToastRequested -= ShowToast;
        state.NavigateRequested -= OnNavigateRequested;
        state.ScanningChanged -= UpdateChrome;
        state.ScanProgressChanged -= OnScanProgress;
        state.DashboardChanged -= OnDashboardChanged;
        state.ToolsChanged -= UpdateChrome;
        state.RecoveryChanged -= OnRecoveryChanged;
        state.RecoveryCatalogChanged -= UpdateRecoveryBadge;

        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _tray = null;
        }
        if (_fullscreen)
        {
            ShellFullscreen.Mark(_hwnd, false);
            _fullscreen = false;
        }
    }

    // ============================ Navigation ============================

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingNav || !IsLoaded) return;
        if (sender is RadioButton { Tag: string key }) Navigate(key);
    }

    private void OnNavigateRequested(string key)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnNavigateRequested(key));
            return;
        }
        SelectNav(key);
        Navigate(key);
    }

    private void SelectNav(string key)
    {
        _syncingNav = true;
        try
        {
            var target = key.ToLowerInvariant() switch
            {
                "duplicates" => NavDuplicates,
                "archives" => NavArchives,
                "explorer" => NavExplorer,
                "recovery" => NavRecovery,
                "activity" => NavActivity,
                "settings" => NavSettings,
                _ => NavDashboard
            };
            target.IsChecked = true;
        }
        finally
        {
            _syncingNav = false;
        }
    }

    private void Navigate(string key, bool animate = true)
    {
        key = key.ToLowerInvariant();
        _currentPage = key;
        PageCrumb.Text = key switch
        {
            "duplicates" => "Duplicate Finder",
            "archives" => "Archives",
            "explorer" => "Explorer",
            "recovery" => "Auto Delete ZFILES",
            "activity" => "Activity",
            "settings" => "Settings",
            _ => "Dashboard"
        };

        if (!_pages.TryGetValue(key, out var page))
        {
            try
            {
                page = CreatePage(key);
                _pages[key] = page;
            }
            catch (Exception ex)
            {
                AppLogger.Instance.Error("Could not open page: " + key, ex.Message);
                ShowToast("Could not open that page: " + ex.Message);
                return;
            }
        }

        if (ReferenceEquals(PageHost.Content, page))
        {
            _ = ActivateAsync(page);
            return;
        }

        PageHost.Content = page;
        if (animate)
        {
            page.Opacity = 0;
            var shift = new TranslateTransform(16, 0);
            page.RenderTransform = shift;
            page.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
            shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(16, 0, TimeSpan.FromMilliseconds(280))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }
        _ = ActivateAsync(page);
    }

    private static async Task ActivateAsync(UserControl page)
    {
        if (page is not IAppPage appPage) return;
        try
        {
            await appPage.ActivateAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error("Page refresh failed: " + page.GetType().Name, ex.Message);
        }
    }

    private UserControl CreatePage(string key) => key switch
    {
        "duplicates" => new DuplicatesView(),
        "archives" => new ArchivesView(),
        "explorer" => new ExplorerView(),
        "recovery" => new RecoveryView(),
        "activity" => new ActivityView(),
        "settings" => new SettingsView(),
        _ => new DashboardView()
    };

    // ============================ Window chrome ============================

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsInteractive(e.OriginalSource as DependencyObject)) return;
        if (e.ClickCount == 2)
        {
            ToggleFullscreen();
            return;
        }
        if (e.ButtonState != MouseButtonState.Pressed) return;

        if (_fullscreen)
        {
            ExitFullscreenToWindowed(e);
            return;
        }

        try { DragMove(); } catch (InvalidOperationException) { }
    }

    private void ExitFullscreenToWindowed(MouseButtonEventArgs e)
    {
        var screenPoint = PointToScreen(e.GetPosition(this));
        var relativeX = ActualWidth > 0 ? e.GetPosition(this).X / ActualWidth : 0.5;

        ShellFullscreen.Mark(_hwnd, false);
        _fullscreen = false;
        WindowRoot.BorderThickness = new Thickness(1);
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(7),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        });

        var work = SystemParameters.WorkArea;
        var width = Math.Min(1180, work.Width * 0.86);
        var height = Math.Min(820, work.Height * 0.86);
        width = Math.Max(960, width);
        height = Math.Max(680, height);

        Left = Math.Clamp(screenPoint.X - (width * relativeX), work.Left, work.Right - width);
        Top = Math.Clamp(screenPoint.Y - 24, work.Top, work.Bottom - height);
        Width = width;
        Height = height;
        WindowState = WindowState.Normal;
        _restoreState = WindowState.Normal;
        _restoreBounds = new Rect(Left, Top, Width, Height);
        UpdateMaximizeGlyph();

        try { DragMove(); } catch (InvalidOperationException) { }
    }

    private static bool IsInteractive(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is Button or RadioButton or TextBox or System.Windows.Controls.Primitives.ScrollBar) return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreen()
    {
        if (_fullscreen) ExitFullscreen();
        else EnterFullscreen();
    }

    private void EnterFullscreen()
    {
        if (_fullscreen) return;
        _restoreState = WindowState;
        _restoreBounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, Width, Height)
            : RestoreBounds;
        WindowState = WindowState.Normal;
        _hwnd = new WindowInteropHelper(this).Handle;
        ShellFullscreen.FillMonitor(_hwnd);
        ShellFullscreen.Mark(_hwnd, true);
        _fullscreen = true;
        WindowRoot.BorderThickness = new Thickness(0);
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(0),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        });
        UpdateMaximizeGlyph();
    }

    private void ExitFullscreen()
    {
        if (!_fullscreen) return;
        ShellFullscreen.Mark(_hwnd, false);
        _fullscreen = false;
        WindowRoot.BorderThickness = new Thickness(1);
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(7),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        });
        WindowState = _restoreState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
        if (_restoreState == WindowState.Normal)
        {
            Left = _restoreBounds.Left;
            Top = _restoreBounds.Top;
            Width = _restoreBounds.Width;
            Height = _restoreBounds.Height;
        }
        UpdateMaximizeGlyph();
    }

    private void OnWindowStateChanged()
    {
        if (_fullscreen && _hwnd != IntPtr.Zero)
            ShellFullscreen.Mark(_hwnd, WindowState != WindowState.Minimized);
        UpdateMaximizeGlyph();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            e.Handled = true;
            ToggleFullscreen();
            return;
        }
        if (e.Key == Key.Escape && _fullscreen)
        {
            e.Handled = true;
            ExitFullscreen();
        }
    }

    private void UpdateMaximizeGlyph()
    {
        if (MaximizeGlyph is null) return;
        MaximizeGlyph.Text = _fullscreen ? "\uE923" : "\uE740";
        if (MaximizeButton is not null)
            MaximizeButton.ToolTip = _fullscreen ? "Exit full screen (F11)" : "Full screen (F11)";
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void RecoveryPill_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        SelectNav("recovery");
        Navigate("recovery");
    }

    // ============================ Chrome state ============================

    private void OnScanProgress(ScanProgress progress)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnScanProgress(progress));
            return;
        }
        StatusText.Text = progress.Phase switch
        {
            ScanPhase.Completed => "Scan complete",
            ScanPhase.Failed => "Scan failed",
            ScanPhase.Cancelled => "Scan cancelled",
            ScanPhase.Saving => "Saving index…",
            _ => $"Indexing · {progress.FilesSeen:N0} files · {Format.Bytes(progress.BytesSeen)}"
        };
        StatusDetail.Text = progress.CurrentPath;
    }

    private void OnDashboardChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(OnDashboardChanged);
            return;
        }
        UpdateSidebarMetrics();
        UpdateRecoveryBadge();
    }

    private void UpdateChrome()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(UpdateChrome);
            return;
        }
        var state = AppState.Current;
        var scanning = state.IsScanning;
        ScanStrip.Visibility = scanning ? Visibility.Visible : Visibility.Collapsed;
        SidebarScanLabel.Text = scanning ? "Cancel scan" : "Scan now";
        if (scanning)
        {
            StatusText.Text = "Indexing in background…";
            StatusDot.Fill = (Brush)FindResource("Brush.Warning");
        }
        else if (StatusText.Text.StartsWith("Indexing", StringComparison.Ordinal))
        {
            StatusText.Text = "Ready";
            StatusDetail.Text = "";
            StatusDot.Fill = (Brush)FindResource("Brush.Success");
        }

        var running = state.Recovery.IsRunning;
        RecoveryPillText.Text = running ? "Auto Delete watching" : "Auto Delete off";
        RecoveryDot.Fill = (Brush)FindResource(running ? "Brush.Success" : "Brush.TextMuted");
        StatusDot.Fill = scanning
            ? (Brush)FindResource("Brush.Warning")
            : (Brush)FindResource(running ? "Brush.Success" : "Brush.TextMuted");

        var tools = state.Tools;
        ToolsStatus.Text = tools.WinRarInstalled
            ? $"WinRAR {(string.IsNullOrWhiteSpace(tools.WinRarVersion) ? "ready" : tools.WinRarVersion)}" +
              (tools.SevenZipInstalled ? " · 7-Zip ready" : "")
            : tools.SevenZipInstalled ? "7-Zip ready" : "ZIP engine ready";

        if (_trayRecoveryItem is not null)
            _trayRecoveryItem.Text = running ? "Pause Auto Delete ZFILES" : "Resume Auto Delete ZFILES";
        UpdateRecoveryBadge();
    }

    private void UpdateSidebarMetrics()
    {
        try
        {
            var state = AppState.Current;
            var roots = state.Database.GetRoots();
            var indexed = roots.Sum(r => r.Bytes);
            var files = roots.Sum(r => r.Files);
            SidebarIndexed.Text = indexed > 0 ? Format.Bytes(indexed) : "—";
            SidebarIndexedFiles.Text = files > 0 ? $"{files:N0} files" : "";
            var drives = state.GetDrives();
            var capacity = drives.Sum(d => d.TotalBytes);
            var used = drives.Sum(d => d.UsedBytes);
            SidebarCapacity.Value = capacity <= 0 ? 0 : Math.Clamp(indexed / (double)capacity * 100, 0, 100);
            SidebarCapacityText.Text = roots.Count == 0
                ? "Scan to build your local index."
                : $"{roots.Count} root{(roots.Count == 1 ? "" : "s")} · {Format.Bytes(used)} in use";
        }
        catch
        {
            // Metrics are cosmetic; never let them take down the shell.
        }
    }

    private void UpdateRecoveryBadge()
    {
        // CatalogChanged fires from the recovery loop thread; the badge is UI.
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(UpdateRecoveryBadge);
            return;
        }
        try
        {
            var pending = AppState.Current.Database.GetRecoveryRecords(400)
                .Count(r => r.StateValue == RecoveryState.AwaitingConfirmation);
            RecoveryBadge.Visibility = pending > 0 ? Visibility.Visible : Visibility.Collapsed;
            RecoveryBadgeText.Text = pending > 99 ? "99+" : pending.ToString();
        }
        catch
        {
            RecoveryBadge.Visibility = Visibility.Collapsed;
        }
    }

    private void OnRecoveryChanged(RecoveryRecord record)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnRecoveryChanged(record));
            return;
        }
        UpdateRecoveryBadge();
        UpdateChrome();
        if (record.StateValue == RecoveryState.AwaitingConfirmation)
            ShowToast($"Recovery ready to approve: {record.ArchiveName}");
        else if (record.StateValue == RecoveryState.Removed)
            ShowToast($"Recovered {Format.Bytes(record.RecoveredBytes)} from {record.ArchiveName}");
    }

    private void SidebarScan_Click(object sender, RoutedEventArgs e)
    {
        var state = AppState.Current;
        if (state.IsScanning)
        {
            state.CancelScan();
            return;
        }
        ShowToast("Indexing your drives in the background. You can keep working.");
        _ = state.RunScanAsync(null, CancellationToken.None);
    }

    // ============================ Toast ============================

    public void ShowToast(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => ShowToast(message));
            return;
        }
        if (string.IsNullOrWhiteSpace(message)) return;
        ToastText.Text = message;
        ToastHost.IsHitTestVisible = false;
        ToastHost.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(200)));
        ToastShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void HideToast()
    {
        ToastHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(280)));
        ToastShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, TimeSpan.FromMilliseconds(280)));
    }

    // ============================ Tray ============================

    private void CreateTrayIcon()
    {
        try
        {
            var icon = string.IsNullOrEmpty(Environment.ProcessPath)
                ? null
                : Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath);
            _tray = new Forms.NotifyIcon
            {
                Icon = icon ?? Drawing.SystemIcons.Application,
                Text = "StorageSense",
                Visible = true
            };
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Open StorageSense", null, (_, _) => RestoreFromTray());
            menu.Items.Add(new Forms.ToolStripSeparator());
            _trayRecoveryItem = new Forms.ToolStripMenuItem("Pause Auto Delete ZFILES", null, (_, _) =>
            {
                var state = AppState.Current;
                state.Settings.RecoveryEnabled = !state.Recovery.IsRunning;
                state.ApplyRecoverySettings();
                ShowToast(state.Settings.RecoveryEnabled ? "Auto Delete ZFILES resumed." : "Auto Delete ZFILES paused.");
            });
            menu.Items.Add(_trayRecoveryItem);
            menu.Items.Add("Open data folder", null, (_, _) =>
            {
                try { System.Diagnostics.Process.Start("explorer.exe", AppPaths.DataRoot); } catch { }
            });
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Exit", null, (_, _) => Dispatcher.Invoke(Close));
            _tray.ContextMenuStrip = menu;
            _tray.DoubleClick += (_, _) => RestoreFromTray();
            _tray.BalloonTipTitle = "StorageSense";
            _tray.BalloonTipText = "Still watching for extracted archives in the background.";
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warn("Tray icon unavailable.", ex.Message);
        }
    }

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }
}
