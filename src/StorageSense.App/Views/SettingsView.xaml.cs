using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using StorageSense.App.Dialogs;
using StorageSense.Core;

namespace StorageSense.App.Views;

public partial class SettingsView : UserControl, IAppPage
{
    private bool _syncing;
    private bool _loaded;

    public SettingsView()
    {
        InitializeComponent();
        var version = typeof(SettingsView).Assembly.GetName().Version;
        AboutVersionText.Text = version is null
            ? "StorageSense"
            : $"StorageSense {version.Major}.{version.Minor}.{version.Build}";
        AppState.Current.ToolsChanged += OnToolsChanged;
        Loaded += (_, _) => LoadSettings();
    }

    public Task ActivateAsync()
    {
        LoadSettings();
        return Task.CompletedTask;
    }

    private void OnToolsChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(UpdateTools);
            return;
        }
        UpdateTools();
    }

    private void LoadSettings()
    {
        _syncing = true;
        try
        {
            var state = AppState.Current;
            var settings = state.Settings;
            DarkTheme.IsChecked = settings.Theme != "light";
            LightTheme.IsChecked = settings.Theme == "light";
            IncludeSystemSwitch.IsChecked = settings.IncludeSystemFolders;
            ReparseSwitch.IsChecked = settings.FollowReparsePoints;
            ScanStartupSwitch.IsChecked = settings.ScanOnStartup;
            RecycleSwitch.IsChecked = settings.UseRecycleBin;
            SizeOnlySwitch.IsChecked = settings.AllowSizeOnlyAutoDelete;
            ExcludedBox.Text = string.Join(", ", settings.ExcludedFolders);
            WinRarPathBox.Text = settings.WinRarPath ?? "";
            SelectDuplicateSize(settings.DuplicateMinSizeMb);
            RefreshRoots();
            UpdateTools();
            UpdateIndexSummary();
            DataPathText.Text = AppPaths.DataRoot;
            _loaded = true;
        }
        finally
        {
            _syncing = false;
        }
    }

    private void RefreshRoots()
    {
        var roots = AppState.Current.Settings.ScanRoots.ToList();
        RootsList.ItemsSource = roots;
        RootsEmptyText.Visibility = roots.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SelectDuplicateSize(int megabytes)
    {
        foreach (var item in DuplicateSizeBox.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag?.ToString() == megabytes.ToString())
            {
                DuplicateSizeBox.SelectedItem = item;
                return;
            }
        }
        DuplicateSizeBox.SelectedIndex = 1;
    }

    private void UpdateTools()
    {
        var tools = AppState.Current.Tools;
        WinRarText.Text = tools.WinRar is null
            ? "Not found"
            : tools.WinRar + (string.IsNullOrWhiteSpace(tools.WinRarVersion) ? "" : $"  ({tools.WinRarVersion})");
        UnRarText.Text = tools.UnRar ?? "Not found";
        SevenZipText.Text = tools.SevenZip ?? "Not installed";
        ToolSummaryText.Text = tools.WinRarInstalled
            ? "RAR, RAR5, ZIP and split-volume sets are handled with native WinRAR tooling."
            : tools.SevenZipInstalled
                ? "7-Zip is available. RAR extraction uses SharpCompress with a 7-Zip fallback."
                : "ZIP is handled by the built-in engine. Install WinRAR for the most accurate RAR5 verification.";
    }

    private void UpdateIndexSummary()
    {
        try
        {
            var db = AppState.Current.Database;
            var roots = db.GetRoots();
            var files = roots.Sum(r => r.Files);
            var bytes = roots.Sum(r => r.Bytes);
            IndexSummaryText.Text = files == 0
                ? "The index is empty. A scan will rebuild it."
                : $"{files:N0} files · {Format.Bytes(bytes)} · {roots.Count} root{(roots.Count == 1 ? "" : "s")} · {Path.GetFileName(AppPaths.IndexPath)}";
        }
        catch
        {
            IndexSummaryText.Text = "Index state is unavailable.";
        }
    }

    private void Theme_Checked(object sender, RoutedEventArgs e)
    {
        if (!_loaded || _syncing) return;
        var theme = LightTheme.IsChecked == true ? "light" : "dark";
        AppState.Current.SetTheme(theme);
        AppState.Current.Notify(theme == "light" ? "Light theme applied." : "Dark theme applied.");
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        var state = AppState.Current;
        var settings = state.Settings;
        settings.Theme = LightTheme.IsChecked == true ? "light" : "dark";
        settings.IncludeSystemFolders = IncludeSystemSwitch.IsChecked == true;
        settings.FollowReparsePoints = ReparseSwitch.IsChecked == true;
        settings.ScanOnStartup = ScanStartupSwitch.IsChecked == true;
        settings.UseRecycleBin = RecycleSwitch.IsChecked == true;
        settings.AllowSizeOnlyAutoDelete = SizeOnlySwitch.IsChecked == true;
        if ((DuplicateSizeBox.SelectedItem as ComboBoxItem)?.Tag is string tag && int.TryParse(tag, out var mb))
            settings.DuplicateMinSizeMb = mb;

        var excluded = ExcludedBox.Text
            .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim())
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        settings.ExcludedFolders = excluded;

        var winrar = WinRarPathBox.Text.Trim().Trim('"');
        settings.WinRarPath = string.IsNullOrWhiteSpace(winrar) ? null : winrar;

        state.SaveSettings();
        await state.RefreshToolsAsync();
        UpdateTools();
        UpdateIndexSummary();
        RefreshRoots();
        state.Notify("Settings saved.");
    }

    private void AddRoot_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Add a folder to the scan scope",
            Multiselect = false
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var path = PathPolicy.Normalize(dialog.FolderName);
        if (string.IsNullOrWhiteSpace(path)) return;
        var state = AppState.Current;
        if (state.Settings.ScanRoots.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            state.Notify("That folder is already in the scan scope.");
            return;
        }
        state.Settings.ScanRoots.Add(path);
        state.SaveSettings();
        RefreshRoots();
        state.Notify("Added " + path + " to the scan scope.");
    }

    private void RemoveRoot_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string path) return;
        var state = AppState.Current;
        state.Settings.ScanRoots.RemoveAll(r => string.Equals(r, path, StringComparison.OrdinalIgnoreCase));
        state.SaveSettings();
        RefreshRoots();
        state.Notify("Removed " + path + " from the scan scope.");
    }

    private void DefaultRoots_Click(object sender, RoutedEventArgs e)
    {
        var state = AppState.Current;
        state.Settings.ScanRoots = PathPolicy.DriveRoots(readyOnly: true)
            .Where(r => new DriveInfo(r).DriveType == DriveType.Fixed)
            .ToList();
        state.SaveSettings();
        RefreshRoots();
        state.Notify("Scan scope reset to every fixed drive.");
    }

    private async void DetectTools_Click(object sender, RoutedEventArgs e) => await DetectToolsAsync();

    private async Task DetectToolsAsync()
    {
        var state = AppState.Current;
        var overridePath = WinRarPathBox.Text.Trim().Trim('"');
        state.Settings.WinRarPath = string.IsNullOrWhiteSpace(overridePath) ? null : overridePath;
        state.SaveSettings();
        await state.RefreshToolsAsync();
        UpdateTools();
        state.Notify(state.Tools.WinRarInstalled
            ? "WinRAR detected. RAR and RAR5 verification is available."
            : "No WinRAR install detected. ZIP and 7-Zip paths are still available.");
    }

    private void BrowseWinRar_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select WinRAR.exe",
            Filter = "WinRAR (WinRAR.exe)|WinRAR.exe|Executables (*.exe)|*.exe",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        WinRarPathBox.Text = dialog.FileName;
        _ = DetectToolsAsync();
    }

    private void OpenData_Click(object sender, RoutedEventArgs e) => OpenPath(AppPaths.DataRoot);

    private void OpenLogs_Click(object sender, RoutedEventArgs e) => OpenPath(AppPaths.LogsDirectory);

    private static void OpenPath(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppState.Current.Notify("Could not open that folder: " + ex.Message);
        }
    }

    private void ClearIndex_Click(object sender, RoutedEventArgs e)
    {
        var state = AppState.Current;
        var roots = state.Database.GetRoots();
        var files = roots.Sum(r => r.Files);
        if (files == 0)
        {
            state.Notify("The index is already empty.");
            return;
        }
        var answer = ConfirmDialog.Ask(Window.GetWindow(this),
            "Clear the local index?",
            "Folder totals, duplicate hashes and largest-file data are removed from the database. Files on disk are not touched. Recovery history is kept.",
            "Clear index",
            $"{files:N0} files across {roots.Count} root{(roots.Count == 1 ? "" : "s")} will be removed from the index.",
            danger: true);
        if (!answer.Confirmed) return;
        try
        {
            state.Database.ClearIndex();
            UpdateIndexSummary();
            state.Notify("Index cleared. Files on disk were not touched.");
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error("Index clear failed.", ex.Message);
            state.Notify("Could not clear the index: " + ex.Message);
        }
    }
}
