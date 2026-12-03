using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using StorageSense.App.Converters;
using StorageSense.Core;

namespace StorageSense.App.Views;

public sealed class LogRow
{
    public required LogEntry Entry { get; init; }
    public string Time => Entry.TimestampLocal.ToString("HH:mm:ss");
    public string Level => Entry.Level;
    public string Message => Entry.Message;
    public string Detail => Entry.Detail ?? "";
    public Brush LevelBrush => Entry.Level switch
    {
        "ERROR" => BrushLookup.Theme("Danger"),
        "WARN" => BrushLookup.Theme("Warning"),
        _ => BrushLookup.Theme("Accent")
    };
    public Brush BadgeBrush => Entry.Level switch
    {
        "ERROR" => BrushLookup.Theme("DangerSoft"),
        "WARN" => BrushLookup.Theme("WarningSoft"),
        _ => BrushLookup.Theme("AccentGhost")
    };
}

public partial class ActivityView : UserControl, IAppPage
{
    private readonly ObservableCollection<LogRow> _rows = new();
    private bool _refreshQueued;

    public ActivityView()
    {
        InitializeComponent();
        LogList.ItemsSource = _rows;
        AppLogger.Instance.EntryWritten += OnEntryWritten;
        Loaded += (_, _) => Refresh();
    }

    public Task ActivateAsync()
    {
        Refresh();
        return Task.CompletedTask;
    }

    private void OnEntryWritten(LogEntry entry)
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _refreshQueued = false;
            Refresh();
        });
    }

    private void Refresh()
    {
        var all = AppLogger.Instance.Recent(800);
        var filter = (LevelBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
        var shown = filter == "all"
            ? all
            : all.Where(e => string.Equals(e.Level, filter, StringComparison.OrdinalIgnoreCase)).ToList();

        _rows.Clear();
        foreach (var entry in shown) _rows.Add(new LogRow { Entry = entry });

        InfoCount.Text = all.Count(e => e.Level == "INFO").ToString("N0");
        WarnCount.Text = all.Count(e => e.Level == "WARN").ToString("N0");
        ErrorCount.Text = all.Count(e => e.Level == "ERROR").ToString("N0");
        SummaryText.Text = filter == "all"
            ? $"{all.Count:N0} recent events · live"
            : $"{shown.Count:N0} of {all.Count:N0} events · {filter}";
        LogPathText.Text = AppLogger.Instance.LogFilePath;
        EmptyText.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        LogList.Visibility = shown.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        Refresh();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogsDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", AppPaths.LogsDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppState.Current.Notify("Could not open the log folder: " + ex.Message);
        }
    }
}
