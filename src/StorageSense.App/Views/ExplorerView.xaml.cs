using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using StorageSense.App.Converters;
using StorageSense.Core;

namespace StorageSense.App.Views;

public sealed class ExplorerNode : INotifyPropertyChanged
{
    private bool _isExpanded;
    private bool _loaded;

    public required string Name { get; init; }
    public required string Path { get; init; }
    public bool IsDrive { get; init; }
    public bool HasChildren { get; set; } = true;
    public bool IsProtected { get; init; }
    public bool IsInaccessible { get; init; }
    public ObservableCollection<ExplorerNode> Children { get; } = new();
    public string Glyph => IsDrive ? "\uEDA2" : IsProtected ? "\uE72E" : "\uED25";
    public Brush IconBrush => IsDrive
        ? BrushLookup.Theme("Accent")
        : IsProtected ? BrushLookup.Theme("Warning") : BrushLookup.Theme("TextMuted");
    public string Badge => IsProtected ? "LOCKED" : IsInaccessible ? "NO ACCESS" : "";

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            Raise();
        }
    }

    public bool Loaded
    {
        get => _loaded;
        set { _loaded = value; Raise(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class ExplorerItem
{
    public required string Name { get; init; }
    public required string Path { get; init; }
    public bool IsFolder { get; init; }
    public bool IsProtected { get; init; }
    public bool IsInaccessible { get; init; }
    public long Size { get; init; }
    public bool SizeKnown { get; init; } = true;
    public DateTime ModifiedLocal { get; init; }
    public string Kind { get; init; } = "";
    public string Meta { get; init; } = "";
    public bool HasMeta => !string.IsNullOrWhiteSpace(Meta);
    public string SizeText => SizeKnown ? Format.Bytes(Size) : "—";
    public string ModifiedText => ModifiedLocal == DateTime.MinValue ? "—" : ModifiedLocal.ToString("d MMM yyyy HH:mm");
    public string Glyph => IsFolder ? (IsProtected ? "\uE72E" : "\uED25") : FileGlyphConverter.GlyphFor(System.IO.Path.GetExtension(Name));
    public Brush IconBrush => IsInaccessible
        ? BrushLookup.Theme("Danger")
        : IsProtected ? BrushLookup.Theme("Warning") : BrushLookup.Theme("TextSecondary");
    public Brush NameBrush => IsInaccessible ? BrushLookup.Theme("Danger") : BrushLookup.Theme("TextPrimary");
}

public sealed class InstalledAppRow
{
    public required InstalledApp App { get; init; }
    public string Name => App.Name;
    public string Publisher => string.IsNullOrWhiteSpace(App.Publisher) ? "Unknown publisher" : App.Publisher;
    public string Version => string.IsNullOrWhiteSpace(App.Version) ? "—" : App.Version;
    public string Location => string.IsNullOrWhiteSpace(App.InstallLocation) ? "Install location not reported" : App.InstallLocation;
    public string SizeText => App.EstimatedBytes > 0 ? Format.Bytes(App.EstimatedBytes) : "—";
}

public partial class ExplorerView : UserControl, IAppPage
{
    private readonly ObservableCollection<ExplorerNode> _roots = new();
    private readonly ObservableCollection<ExplorerItem> _items = new();
    private readonly ObservableCollection<InstalledAppRow> _apps = new();
    private string? _currentPath;
    private string? _searchQuery;
    private bool _descending;
    private bool _appsLoaded;
    private bool _appsBusy;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _appsCts;
    private long _currentFolderBytes;

    public ExplorerView()
    {
        InitializeComponent();
        FolderTree.ItemsSource = _roots;
        ItemList.ItemsSource = _items;
        AppList.ItemsSource = _apps;
        FolderTree.AddHandler(TreeViewItem.ExpandedEvent, new RoutedEventHandler(Tree_Expanded));
        FolderTree.SelectedItemChanged += Tree_Selected;
        UpdateDirectionGlyph();
        Loaded += async (_, _) =>
        {
            if (_roots.Count == 0) await LoadRootsAsync();
        };
    }

    public async Task ActivateAsync()
    {
        if (_roots.Count == 0)
        {
            await LoadRootsAsync();
            return;
        }
        if (AppsModeButton.IsChecked == true)
        {
            if (!_appsLoaded) await LoadAppsAsync(computeSizes: false);
            return;
        }
        if (_currentPath is not null) await LoadFolderAsync(_currentPath);
    }

    // ============================ Tree ============================

    private async Task LoadRootsAsync()
    {
        _roots.Clear();
        var scanRoots = AppState.Current.Settings.ScanRoots
            .Select(PathPolicy.Normalize)
            .Where(Directory.Exists)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                if (!drive.IsReady) continue;
                var root = PathPolicy.Normalize(drive.RootDirectory.FullName);
                var label = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                    ? (drive.DriveType == DriveType.Removable ? "Removable disk" : "Local disk")
                    : drive.VolumeLabel;
                var node = new ExplorerNode
                {
                    Name = $"{label} ({drive.Name.TrimEnd('\\')})",
                    Path = root,
                    IsDrive = true,
                    IsProtected = false
                };
                node.HasChildren = HasChildren(root);
                if (node.HasChildren) node.Children.Add(Placeholder());
                _roots.Add(node);
                scanRoots.Remove(root);
            }
            catch
            {
                // A drive can vanish between enumeration and inspection.
            }
        }

        foreach (var extra in scanRoots)
        {
            if (string.IsNullOrWhiteSpace(extra)) continue;
            var node = new ExplorerNode
            {
                Name = extra.TrimEnd('\\'),
                Path = extra,
                IsDrive = false,
                IsProtected = PathPolicy.IsHardProtected(extra)
            };
            node.HasChildren = HasChildren(extra);
            if (node.HasChildren) node.Children.Add(Placeholder());
            _roots.Add(node);
        }

        TreeStatusText.Text = _roots.Count == 0
            ? "no roots"
            : $"{_roots.Count} root{(_roots.Count == 1 ? "" : "s")}";
        TreeEmptyText.Visibility = _roots.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (_roots.Count > 0 && _currentPath is null)
        {
            var first = _roots[0];
            first.IsExpanded = true;
            await LoadFolderAsync(first.Path);
        }
    }

    private static ExplorerNode Placeholder() => new()
    {
        Name = "…",
        Path = "",
        HasChildren = false
    };

    private bool HasChildren(string path)
    {
        try
        {
            var db = AppState.Current.Database;
            if (db.IsDirectoryIndexed(path))
            {
                var row = db.GetDirectory(path);
                if (row is not null) return row.SubdirCount > 0;
            }
            var info = new DirectoryInfo(path);
            using var enumerator = info.EnumerateDirectories().GetEnumerator();
            return enumerator.MoveNext();
        }
        catch
        {
            return false;
        }
    }

    private void Tree_Selected(object? sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is not ExplorerNode node || string.IsNullOrWhiteSpace(node.Path)) return;
        _ = NavigateFromTreeAsync(node);
    }

    private async Task NavigateFromTreeAsync(ExplorerNode node)
    {
        var path = node.Path;
        if (!string.Equals(_currentPath, path, StringComparison.OrdinalIgnoreCase))
            await LoadFolderAsync(path);
    }

    private async void Tree_Expanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not TreeViewItem { DataContext: ExplorerNode node }) return;
        if (node.Loaded || string.IsNullOrWhiteSpace(node.Path)) return;
        node.Loaded = true;
        node.Children.Clear();
        try
        {
            var db = AppState.Current.Database;
            var subs = await Task.Run(() => db.GetSubdirectories(node.Path));
            if (subs.Count > 0)
            {
                foreach (var row in subs.OrderByDescending(r => r.TotalSize).ThenBy(r => System.IO.Path.GetFileName(r.Path)))
                    node.Children.Add(NodeFromRow(row));
            }
            else if (Directory.Exists(node.Path))
            {
                var live = await Task.Run(() => EnumerateLiveDirectories(node.Path));
                foreach (var child in live) node.Children.Add(child);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warn("Explorer tree expansion failed: " + node.Path, ex.Message);
        }
        if (node.Children.Count == 0)
        {
            node.HasChildren = false;
            node.Children.Add(new ExplorerNode
            {
                Name = "(empty)",
                Path = node.Path,
                HasChildren = false
            });
        }
    }

    private static ExplorerNode NodeFromRow(DirectoryRow row)
    {
        var node = new ExplorerNode
        {
            Name = string.IsNullOrWhiteSpace(System.IO.Path.GetFileName(row.Path))
                ? row.Path
                : System.IO.Path.GetFileName(row.Path),
            Path = row.Path,
            IsProtected = PathPolicy.IsHardProtected(row.Path),
            IsInaccessible = !row.Accessible
        };
        node.HasChildren = row.SubdirCount > 0;
        if (node.HasChildren) node.Children.Add(Placeholder());
        return node;
    }

    private static List<ExplorerNode> EnumerateLiveDirectories(string parent)
    {
        var list = new List<ExplorerNode>();
        try
        {
            var info = new DirectoryInfo(parent);
            foreach (var dir in info.EnumerateDirectories())
            {
                try
                {
                    if (PathPolicy.ShouldSkipDirectory(dir.FullName)) continue;
                    var node = new ExplorerNode
                    {
                        Name = dir.Name,
                        Path = dir.FullName,
                        IsProtected = PathPolicy.IsHardProtected(dir.FullName)
                    };
                    node.HasChildren = true;
                    node.Children.Add(Placeholder());
                    list.Add(node);
                }
                catch
                {
                    // Skip entries whose attributes cannot be read.
                }
            }
        }
        catch
        {
            // An unreadable directory simply has no live children.
        }
        return list
            .OrderBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    // ============================ Folder loading ============================

    private sealed record FolderSnapshot(
        string Path,
        DirectoryRow? Row,
        IReadOnlyList<DirectoryRow> Subdirectories,
        IReadOnlyList<FileEntry> Files,
        bool Indexed,
        bool Accessible,
        string? Error);

    private async Task LoadFolderAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        path = PathPolicy.Normalize(path.Trim().Trim('"'));
        if (!Directory.Exists(path) && !AppState.Current.Database.IsDirectoryIndexed(path))
        {
            AppState.Current.Notify("That folder is not on disk and is not in the index.");
            return;
        }

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var token = _loadCts.Token;

        _currentPath = path;
        PathBox.Text = path;
        FolderTitle.Text = DescribeFolder(path);
        FolderPathText.Text = path;
        FolderProtectedBadge.Visibility = PathPolicy.IsHardProtected(path) ? Visibility.Visible : Visibility.Collapsed;
        FolderAccessBadge.Visibility = Visibility.Collapsed;
        ListTitle.Text = "Contents";
        ListSubtitle.Text = "Subfolders first, then files.";
        ListEmptyText.Visibility = Visibility.Collapsed;
        LiveNotice.Visibility = Visibility.Collapsed;
        LoadingRing.Visibility = Visibility.Visible;
        ScanHintText.Text = "Reading…";
        ListEmptyText.Text = "This folder is empty.";
        _items.Clear();

        try
        {
            var snapshot = await Task.Run(() => ReadSnapshot(path, token), token);
            if (token.IsCancellationRequested) return;
            ApplySnapshot(snapshot);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Instance.Warn("Explorer folder load failed: " + path, ex.Message);
            ScanHintText.Text = "Could not read this folder";
            ListEmptyText.Text = "StorageSense could not read this folder. It may be protected or disconnected.";
            ListEmptyText.Visibility = Visibility.Visible;
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                LoadingRing.Visibility = Visibility.Collapsed;
                ScanHintText.Text = "";
            }
        }
    }

    private FolderSnapshot ReadSnapshot(string path, CancellationToken ct)
    {
        var db = AppState.Current.Database;
        var indexed = db.IsDirectoryIndexed(path);
        var row = indexed ? db.GetDirectory(path) : null;
        var subs = indexed ? db.GetSubdirectories(path) : Array.Empty<DirectoryRow>();
        var files = indexed ? db.GetFilesInDirectory(path) : Array.Empty<FileEntry>();
        var accessible = row?.Accessible ?? true;
        string? error = null;
        if (!indexed)
        {
            var subList = new List<DirectoryRow>();
            var fileList = new List<FileEntry>();
            // IgnoreInaccessible keeps one denied child from aborting the whole
            // listing, and the finally block keeps whatever was collected.
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                ReturnSpecialDirectories = false,
                AttributesToSkip = 0
            };
            try
            {
                var info = new DirectoryInfo(path);
                foreach (var dir in info.EnumerateDirectories("*", options))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (PathPolicy.ShouldSkipDirectory(dir.FullName)) continue;
                        subList.Add(new DirectoryRow(
                            dir.FullName,
                            path,
                            dir.Root.FullName,
                            0,
                            0,
                            0,
                            true,
                            new DateTimeOffset(dir.LastWriteTimeUtc).ToUnixTimeSeconds()));
                    }
                    catch { }
                }
                foreach (var file in info.EnumerateFiles("*", options))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        fileList.Add(new FileEntry(
                            file.FullName,
                            path,
                            file.Name,
                            file.Extension,
                            file.Length,
                            file.CreationTimeUtc,
                            file.LastWriteTimeUtc,
                            file.Attributes));
                    }
                    catch { }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                accessible = false;
                error = ex.Message;
            }
            finally
            {
                subs = subList.OrderByDescending(s => s.TotalSize).ToArray();
                files = fileList.OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            }
        }
        return new FolderSnapshot(path, row, subs, files, indexed, accessible, error);
    }

    private async void ApplySnapshot(FolderSnapshot snapshot)
    {
        var path = snapshot.Path;
        var subCount = snapshot.Row?.SubdirCount ?? snapshot.Subdirectories.Count;
        var fileCount = snapshot.Row?.FileCount ?? snapshot.Files.Count;
        _currentFolderBytes = snapshot.Row?.TotalSize ?? 0;

        StatSize.Text = snapshot.Row is { TotalSize: > 0 } ? Format.Bytes(snapshot.Row.TotalSize) : "—";
        StatFiles.Text = snapshot.Row is not null ? Format.Count(snapshot.Row.FileCount) : Format.Count(snapshot.Files.Count);
        StatFolders.Text = snapshot.Row is not null ? Format.Count(snapshot.Row.SubdirCount) : Format.Count(snapshot.Subdirectories.Count);
        StatParent.Text = "—";
        StatDrive.Text = "—";
        var modified = snapshot.Row is { ModifiedUnix: > 0 }
            ? DateTimeOffset.FromUnixTimeSeconds(snapshot.Row.ModifiedUnix).LocalDateTime
            : Directory.Exists(path) ? Directory.GetLastWriteTime(path) : DateTime.MinValue;
        StatModified.Text = modified == DateTime.MinValue ? "—" : modified.ToString("d MMM yyyy");
        FolderAccessBadge.Visibility = snapshot.Accessible ? Visibility.Collapsed : Visibility.Visible;

        if (snapshot.Row is not null)
        {
            var parent = System.IO.Path.GetDirectoryName(path.TrimEnd('\\'));
            if (!string.IsNullOrWhiteSpace(parent) && snapshot.Row.TotalSize > 0)
            {
                var parentRow = await Task.Run(() => AppState.Current.Database.GetDirectory(parent));
                if (parentRow is { TotalSize: > 0 })
                    StatParent.Text = $"{(double)snapshot.Row.TotalSize / parentRow.TotalSize * 100:0.#}%";
            }
            ApplyDriveShare(snapshot.Row.TotalSize);
            UpdateTreeSelection(path);
        }
        else
        {
            LiveNotice.Visibility = Visibility.Visible;
            LiveNoticeText.Text = snapshot.Error is not null
                ? "This folder could not be read: " + snapshot.Error
                : "This folder is not indexed yet. Entries are read live and totals are measured on the fly; subfolder sizes fill in after a scan.";
        }

        if (_searchQuery is not null)
        {
            ApplySearchResults(_searchQuery);
            return;
        }

        var list = new List<ExplorerItem>();
        if (!snapshot.Indexed && snapshot.Subdirectories.Count == 0 && snapshot.Files.Count == 0 && snapshot.Accessible)
        {
            try
            {
                LiveNoticeText.Text = "This folder is empty, or every entry is protected from indexing.";
            }
            catch { }
        }

        foreach (var row in snapshot.Subdirectories)
        {
            var name = System.IO.Path.GetFileName(row.Path.TrimEnd('\\'));
            var meta = row.TotalSize > 0 || row.FileCount > 0
                ? $"{Format.Count(row.FileCount)} files · {Format.Count(row.SubdirCount)} folders"
                : "";
            list.Add(new ExplorerItem
            {
                Name = name,
                Path = row.Path,
                IsFolder = true,
                IsProtected = PathPolicy.IsHardProtected(row.Path),
                IsInaccessible = !row.Accessible,
                Size = row.TotalSize,
                SizeKnown = snapshot.Indexed && (row.TotalSize > 0 || row.FileCount == 0),
                ModifiedLocal = row.ModifiedUnix > 0
                    ? DateTimeOffset.FromUnixTimeSeconds(row.ModifiedUnix).LocalDateTime
                    : DateTime.MinValue,
                Kind = "Folder",
                Meta = meta
            });
        }

        foreach (var file in snapshot.Files)
        {
            list.Add(new ExplorerItem
            {
                Name = file.Name,
                Path = file.Path,
                IsFolder = false,
                IsProtected = PathPolicy.IsHardProtected(file.Path),
                IsInaccessible = false,
                Size = file.Size,
                ModifiedLocal = file.ModifiedUtc.Kind == DateTimeKind.Utc
                    ? file.ModifiedUtc.ToLocalTime()
                    : file.ModifiedUtc,
                Kind = FileKindLabel(file.Extension)
            });
        }

        ApplyItems(list);
        ListSubtitle.Text = snapshot.Indexed
            ? $"From the local index · {Format.Count(subCount)} folders · {Format.Count(fileCount)} files"
            : $"Read live · {Format.Count(snapshot.Subdirectories.Count)} folders · {Format.Count(snapshot.Files.Count)} files";

        // List first, measurement second: a live drive root can take a long time
        // and must never hold the directory listing hostage.
        if (!snapshot.Indexed && snapshot.Accessible && !IsDriveRoot(path))
            await MeasureLiveFolderAsync(path);
    }

    private static bool IsDriveRoot(string path)
    {
        var root = System.IO.Path.GetPathRoot(path);
        return !string.IsNullOrEmpty(root) &&
               string.Equals(root.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    // Drive roots have no file name; show the volume label instead of "C:\" twice.
    private static string DescribeFolder(string path)
    {
        var name = System.IO.Path.GetFileName(path.TrimEnd('\\'));
        if (!string.IsNullOrWhiteSpace(name)) return name;
        var trimmed = path.TrimEnd('\\');
        try
        {
            var drive = new DriveInfo(System.IO.Path.GetPathRoot(path) ?? path);
            if (!drive.IsReady) return trimmed;
            var label = drive.VolumeLabel;
            return string.IsNullOrWhiteSpace(label) ? $"Drive {drive.Name.TrimEnd('\\')}" : $"{label} ({drive.Name.TrimEnd('\\')})";
        }
        catch
        {
            return trimmed;
        }
    }

    private async Task MeasureLiveFolderAsync(string path)
    {
        var token = _loadCts?.Token ?? CancellationToken.None;
        LoadingRing.Visibility = Visibility.Visible;
        ScanHintText.Text = "Measuring folder…";
        try
        {
            var result = await FolderAnalyzer.ComputeAsync(path, null, token);
            if (token.IsCancellationRequested || !string.Equals(_currentPath, path, StringComparison.OrdinalIgnoreCase)) return;
            _currentFolderBytes = result.Bytes;
            StatSize.Text = Format.Bytes(result.Bytes);
            StatFiles.Text = Format.Count(result.Files);
            StatFolders.Text = Format.Count(result.Folders);
            ApplyDriveShare(result.Bytes);
            var parent = System.IO.Path.GetDirectoryName(path.TrimEnd('\\'));
            if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
            {
                var parentResult = await FolderAnalyzer.ComputeAsync(parent, null, token);
                if (parentResult.Bytes > 0)
                    StatParent.Text = $"{(double)result.Bytes / parentResult.Bytes * 100:0.#}%";
            }
            ListSubtitle.Text = $"Read live · {Format.Count(result.Files)} files · {Format.Count(result.Folders)} folders · {Format.Bytes(result.Bytes)}";
            ScanHintText.Text = "";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Instance.Warn("Live folder measurement failed: " + path, ex.Message);
            ScanHintText.Text = "Size unavailable";
        }
        finally
        {
            if (string.Equals(_currentPath, path, StringComparison.OrdinalIgnoreCase))
                LoadingRing.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyDriveShare(long bytes)
    {
        try
        {
            var root = System.IO.Path.GetPathRoot(_currentPath ?? "");
            if (string.IsNullOrWhiteSpace(root)) return;
            var drive = new DriveInfo(root);
            if (drive.IsReady && drive.TotalSize > 0 && bytes > 0)
                StatDrive.Text = $"{(double)bytes / drive.TotalSize * 100:0.##}%";
        }
        catch { }
    }

    private void UpdateTreeSelection(string path) => SelectAndExpand(path);

    private static ExplorerNode? FindNode(IEnumerable<ExplorerNode> nodes, string path)
    {
        foreach (var node in nodes)
        {
            if (string.Equals(node.Path, path, StringComparison.OrdinalIgnoreCase)) return node;
            if (node.Children.Count == 0) continue;
            var found = FindNode(node.Children, path);
            if (found is not null) return found;
        }
        return null;
    }

    private void SelectAndExpand(string path)
    {
        var chain = new List<ExplorerNode>();
        if (!BuildChain(_roots, path, chain)) return;

        FolderTree.SelectedItemChanged -= Tree_Selected;
        try
        {
            ItemsControl parent = FolderTree;
            TreeViewItem? target = null;
            foreach (var node in chain)
            {
                parent.UpdateLayout();
                if (parent.ItemContainerGenerator.ContainerFromItem(node) is not TreeViewItem container) break;
                container.IsExpanded = true;
                parent = container;
                target = container;
            }
            if (target is not null)
            {
                target.IsSelected = true;
                target.BringIntoView();
            }
        }
        catch (InvalidOperationException)
        {
            // The container tree can be rebuilt while a lazy expansion lands.
        }
        finally
        {
            FolderTree.SelectedItemChanged += Tree_Selected;
        }
    }

    private static bool BuildChain(IEnumerable<ExplorerNode> nodes, string path, List<ExplorerNode> chain)
    {
        foreach (var node in nodes)
        {
            if (string.Equals(node.Path, path, StringComparison.OrdinalIgnoreCase))
            {
                chain.Add(node);
                return true;
            }
            if (node.Children.Count == 0) continue;
            chain.Add(node);
            if (BuildChain(node.Children, path, chain)) return true;
            chain.RemoveAt(chain.Count - 1);
        }
        return false;
    }

    private void ApplyItems(IEnumerable<ExplorerItem> items)
    {
        var sort = (SortBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "name";
        var list = items.ToList();
        IEnumerable<ExplorerItem> ordered = sort switch
        {
            "size" => list.OrderBy(i => i.Size),
            "date" => list.OrderBy(i => i.ModifiedLocal == DateTime.MinValue ? DateTime.MinValue : i.ModifiedLocal),
            "type" => list.OrderBy(i => i.IsFolder ? "" : i.Kind, StringComparer.CurrentCultureIgnoreCase)
                          .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => list.OrderBy(i => i.IsFolder ? 0 : 1)
                     .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
        };
        if (_descending) ordered = ordered.Reverse();
        if (sort == "name" && !_descending)
            ordered = list.OrderBy(i => i.IsFolder ? 0 : 1)
                          .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase);

        _items.Clear();
        var cap = 4000;
        foreach (var item in ordered.Take(cap)) _items.Add(item);
        ListEmptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (list.Count > cap)
        {
            ListSubtitle.Text = $"Showing {cap:N0} of {list.Count:N0} entries. Narrow the list with search.";
        }
    }

    // ============================ Search ============================

    private void ApplySearchResults(string query)
    {
        var db = AppState.Current.Database;
        if (db.GetTotalFiles() == 0)
        {
            _searchQuery = null;
            AppState.Current.Notify("The index is empty. Scan once, then search by name.");
            return;
        }
        var results = db.SearchFiles(query, null, null, 0, null, null, "size", true, 2000);
        _searchQuery = query;
        ListTitle.Text = "Search results";
        ListSubtitle.Text = $"{results.Count:N0} matches for \"{query}\" · double-click to reveal the file";
        ListEmptyText.Text = "No indexed files match that name.";
        ListEmptyText.Visibility = results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _items.Clear();
        foreach (var file in results)
        {
            _items.Add(new ExplorerItem
            {
                Name = file.Name,
                Path = file.Path,
                IsFolder = false,
                IsProtected = PathPolicy.IsHardProtected(file.Path),
                Size = file.Size,
                ModifiedLocal = file.ModifiedUtc.Kind == DateTimeKind.Utc ? file.ModifiedUtc.ToLocalTime() : file.ModifiedUtc,
                Kind = FileKindLabel(file.Extension),
                Meta = file.Directory
            });
        }
        StatSize.Text = Format.Bytes(results.Sum(f => f.Size));
        StatFiles.Text = Format.Count(results.Count);
        StatFolders.Text = "—";
        StatParent.Text = "—";
        StatDrive.Text = "—";
        StatModified.Text = "—";
    }

    private async void Search_Click(object sender, RoutedEventArgs e)
    {
        var query = SearchBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            _searchQuery = null;
            ListTitle.Text = "Contents";
            if (_currentPath is not null) await LoadFolderAsync(_currentPath);
            return;
        }
        ApplySearchResults(query);
    }

    // ============================ Toolbar ============================

    private async void Up_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPath is null) return;
        var parent = System.IO.Path.GetDirectoryName(_currentPath.TrimEnd('\\'));
        if (string.IsNullOrWhiteSpace(parent)) return;
        await LoadFolderAsync(parent);
        ExpandTo(parent);
    }

    private async void Home_Click(object sender, RoutedEventArgs e)
    {
        if (_roots.Count == 0) return;
        var root = (FolderTree.SelectedItem as ExplorerNode)?.IsDrive == true
            ? (ExplorerNode)FolderTree.SelectedItem!
            : _roots[0];
        root.IsExpanded = true;
        await LoadFolderAsync(root.Path);
    }

    private async void Go_Click(object sender, RoutedEventArgs e) => await GoToTypedPathAsync();

    private async void PathBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await GoToTypedPathAsync();
        }
    }

    private async Task GoToTypedPathAsync()
    {
        var path = PathBox.Text.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            path = PathPolicy.Normalize(path);
        }
        catch
        {
            AppState.Current.Notify("That path is not valid.");
            return;
        }
        if (!Directory.Exists(path))
        {
            AppState.Current.Notify("That folder does not exist.");
            return;
        }
        _searchQuery = null;
        SearchBox.Text = "";
        await LoadFolderAsync(path);
        ExpandTo(path);
    }

    private void ExpandTo(string path) => SelectAndExpand(path);

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Search_Click(sender, e);
    }

    private async void RefreshFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPath is not null) await LoadFolderAsync(_currentPath);
    }

    private void Sort_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyItems(_items);
    }

    private void Direction_Click(object sender, RoutedEventArgs e)
    {
        _descending = !_descending;
        UpdateDirectionGlyph();
        ApplyItems(_items);
    }

    private void UpdateDirectionGlyph()
    {
        DirectionGlyph.Text = _descending ? "\uE74B" : "\uE74A";
        DirectionButton.ToolTip = _descending ? "Descending — click for ascending" : "Ascending — click for descending";
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPath is null) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", _currentPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppState.Current.Notify("Could not open Explorer: " + ex.Message);
        }
    }

    private void ItemList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemList.SelectedItem is not ExplorerItem item) return;
        if (item.IsFolder)
        {
            _searchQuery = null;
            SearchBox.Text = "";
            _ = LoadFolderAsync(item.Path);
            ExpandTo(item.Path);
            return;
        }
        Reveal(item.Path);
    }

    private static void Reveal(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppState.Current.Notify("Could not open Explorer: " + ex.Message);
        }
    }

    private void ItemList_SelectionChanged(object sender, SelectionChangedEventArgs e) { }

    private static string FileKindLabel(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return "File";
        return extension.TrimStart('.').ToUpperInvariant() switch
        {
            "JPG" or "JPEG" => "JPEG image",
            "PNG" => "PNG image",
            "MP4" => "MP4 video",
            "MKV" => "Matroska video",
            "MP3" => "MP3 audio",
            "FLAC" => "FLAC audio",
            "ZIP" => "ZIP archive",
            "RAR" => "RAR archive",
            "7Z" => "7-Zip archive",
            "PDF" => "PDF document",
            "EXE" => "Application",
            "DLL" => "Library",
            "CS" => "C# source",
            "JS" => "JavaScript source",
            "PY" => "Python source",
            "JSON" => "JSON data",
            _ => extension.TrimStart('.').ToUpperInvariant() + " file"
        };
    }

    // ============================ Apps ============================

    private async void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        var apps = AppsModeButton.IsChecked == true;
        BrowseToolbar.Visibility = apps ? Visibility.Collapsed : Visibility.Visible;
        AppsToolbar.Visibility = apps ? Visibility.Visible : Visibility.Collapsed;
        BrowseBody.Visibility = apps ? Visibility.Collapsed : Visibility.Visible;
        AppsBody.Visibility = apps ? Visibility.Visible : Visibility.Collapsed;
        ExplorerSubtitle.Text = apps
            ? "Registry-installed applications with optional on-disk size estimation."
            : "Browse the indexed hierarchy, or read the live filesystem where nothing has been scanned yet.";
        if (apps && !_appsLoaded) await LoadAppsAsync(computeSizes: false);
    }

    private async Task LoadAppsAsync(bool computeSizes)
    {
        if (_appsBusy) return;
        _appsBusy = true;
        _appsCts?.Cancel();
        _appsCts?.Dispose();
        _appsCts = new CancellationTokenSource();
        AppsSummary.Text = computeSizes
            ? "Measuring install folders. This reads file sizes only."
            : "Reading installed applications from the registry.";
        try
        {
            var list = await AppState.Current.InstalledApps.GetAppsAsync(computeSizes, _appsCts.Token);
            _apps.Clear();
            foreach (var app in list) _apps.Add(new InstalledAppRow { App = app });
            _appsLoaded = true;
            AppsEmptyText.Visibility = _apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            var measured = _apps.Count(a => a.App.EstimatedBytes > 0);
            AppsCountText.Text = _apps.Count == 0
                ? "no entries"
                : $"{_apps.Count:N0} apps" + (measured > 0 ? $" · {measured:N0} measured" : "");
            AppsSummary.Text = computeSizes
                ? $"Sizes estimated from install folders · {Format.Bytes(_apps.Sum(a => a.App.EstimatedBytes))} total"
                : "Registry entries from machine and user hives. Calculate sizes to measure install folders.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Instance.Error("Installed apps load failed.", ex.Message);
            AppsSummary.Text = "Could not read the app list: " + ex.Message;
        }
        finally
        {
            _appsBusy = false;
            _appsCts?.Dispose();
            _appsCts = null;
        }
    }

    private async void CalculateApps_Click(object sender, RoutedEventArgs e) => await LoadAppsAsync(computeSizes: true);

    private async void RefreshApps_Click(object sender, RoutedEventArgs e)
    {
        _appsLoaded = false;
        await LoadAppsAsync(computeSizes: false);
    }

    private void AppList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (AppList.SelectedItem is not InstalledAppRow row) return;
        var location = row.App.InstallLocation;
        if (string.IsNullOrWhiteSpace(location) || !Directory.Exists(location))
        {
            AppState.Current.Notify("That application does not report a readable install folder.");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", location) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppState.Current.Notify("Could not open that folder: " + ex.Message);
        }
    }
}
