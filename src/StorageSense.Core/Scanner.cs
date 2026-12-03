using System.Diagnostics;

namespace StorageSense.Core;

public sealed class ScanOptions
{
    public IReadOnlyList<string> Roots { get; set; } = Array.Empty<string>();
    public bool IncludeSystemFolders { get; set; } = true;
    public bool FollowReparsePoints { get; set; }
    public HashSet<string> ExcludedFolderNames { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "$Recycle.Bin", "System Volume Information", "node_modules", ".git"
    };
    public bool UseDefaultSkippedNames { get; set; } = true;
}

public sealed class StorageScanner
{
    private readonly IndexDatabase _database;

    public StorageScanner(IndexDatabase database)
    {
        _database = database;
    }

    public static IReadOnlyList<string> NormalizeRoots(IEnumerable<string> roots)
    {
        var normalized = roots
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(PathPolicy.Normalize)
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(r => r.Length)
            .ToList();
        var result = new List<string>();
        foreach (var root in normalized)
        {
            if (result.Any(existing => PathPolicy.IsUnder(root, existing))) continue;
            result.Add(root);
        }
        return result;
    }

    public Task<ScanResult> ScanAsync(
        ScanOptions options,
        IProgress<ScanProgress>? progress,
        CancellationToken ct)
    {
        return Task.Run(() => ScanInternal(options, progress, ct), ct);
    }

    private ScanResult ScanInternal(ScanOptions options, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        var roots = NormalizeRoots(options.Roots);
        var watch = Stopwatch.StartNew();
        long totalFiles = 0, totalDirs = 0, totalBytes = 0, totalErrors = 0;

        foreach (var root in roots)
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(root)) continue;

            var errors = 0L;
            var reportTimer = Stopwatch.StartNew();
            long filesSeen = 0, dirsSeen = 0, bytesSeen = 0;
            progress?.Report(new ScanProgress
            {
                Root = root,
                Phase = ScanPhase.Preparing,
                Elapsed = watch.Elapsed
            });

            var accessor = new RootAccessor(root, options, ct);
            RootWriteSession? session = null;
            try
            {
                session = _database.BeginRootWrite(root);
                var directories = accessor.Enumerate(
                    onBatch: files =>
                    {
                        session.AddFiles(files);
                        filesSeen += files.Count;
                        foreach (var f in files) bytesSeen += f.Size;
                    },
                    onDirectory: _ => { },
                    onProgress: current =>
                    {
                        if (reportTimer.ElapsedMilliseconds < 250) return;
                        reportTimer.Restart();
                        progress?.Report(new ScanProgress
                        {
                            Root = root,
                            Phase = ScanPhase.Enumerating,
                            FilesSeen = filesSeen,
                            DirectoriesSeen = dirsSeen,
                            BytesSeen = bytesSeen,
                            Errors = errors,
                            CurrentPath = current,
                            Elapsed = watch.Elapsed
                        });
                    },
                    onError: _ =>
                    {
                        Interlocked.Increment(ref errors);
                    },
                    onDirectoryEntered: () => Interlocked.Increment(ref dirsSeen));

                var dirRows = accessor.BuildDirectoryRows(root, directories);
                progress?.Report(new ScanProgress
                {
                    Root = root,
                    Phase = ScanPhase.Saving,
                    FilesSeen = filesSeen,
                    DirectoriesSeen = dirsSeen,
                    BytesSeen = bytesSeen,
                    Errors = errors,
                    Elapsed = watch.Elapsed
                });
                session.WriteDirectories(dirRows);
                session.Complete(dirRows.Count, errors);
                session = null;

                totalFiles += accessor.TotalFiles;
                totalDirs += dirRows.Count;
                totalBytes += accessor.TotalBytes;
                totalErrors += errors;
                AppLogger.Instance.Info(
                    $"Indexed {root}",
                    $"{accessor.TotalFiles:N0} files, {dirRows.Count:N0} folders, {Format.Bytes(accessor.TotalBytes)}, {errors} access errors");
                progress?.Report(new ScanProgress
                {
                    Root = root,
                    Phase = ScanPhase.Completed,
                    FilesSeen = accessor.TotalFiles,
                    DirectoriesSeen = dirRows.Count,
                    BytesSeen = accessor.TotalBytes,
                    Errors = errors,
                    Elapsed = watch.Elapsed
                });
            }
            catch (OperationCanceledException)
            {
                session?.Dispose();
                progress?.Report(new ScanProgress
                {
                    Root = root,
                    Phase = ScanPhase.Cancelled,
                    FilesSeen = filesSeen,
                    DirectoriesSeen = dirsSeen,
                    Errors = errors,
                    Elapsed = watch.Elapsed
                });
                return new ScanResult(roots, totalFiles, totalDirs, totalBytes, totalErrors, watch.Elapsed, true);
            }
            catch (Exception ex)
            {
                session?.Dispose();
                totalErrors++;
                AppLogger.Instance.Error($"Indexing failed for {root}", ex.ToString());
                progress?.Report(new ScanProgress
                {
                    Root = root,
                    Phase = ScanPhase.Failed,
                    FilesSeen = filesSeen,
                    DirectoriesSeen = dirsSeen,
                    Errors = errors + 1,
                    Message = ex.Message,
                    Elapsed = watch.Elapsed
                });
            }
        }

        watch.Stop();
        return new ScanResult(roots, totalFiles, totalDirs, totalBytes, totalErrors, watch.Elapsed, false);
    }

    private sealed class DirAccumulator
    {
        public required string Path { get; init; }
        public required string Parent { get; init; }
        public long DirectSize;
        public long TotalSize;
        public long FileCount;
        public long SubdirCount;
        public bool Accessible = true;
        public long ModifiedUnix;
        public int Depth;
    }

    private sealed class DirectoryScanData
    {
        public Dictionary<string, DirAccumulator> Map { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class RootAccessor
    {
        private readonly string _root;
        private readonly ScanOptions _options;
        private readonly CancellationToken _ct;
        private readonly DirectoryScanData _data = new();
        private long _totalFiles;
        private long _totalBytes;

        public RootAccessor(string root, ScanOptions options, CancellationToken ct)
        {
            _root = root;
            _options = options;
            _ct = ct;
        }

        public long TotalFiles => _totalFiles;
        public long TotalBytes => _totalBytes;

        public DirectoryScanData Enumerate(
            Action<IReadOnlyList<FileEntry>> onBatch,
            Action<string> onDirectory,
            Action<string> onProgress,
            Action<string> onError,
            Action onDirectoryEntered)
        {
            var pending = new Stack<(string Path, string Parent, int Depth)>();
            pending.Push((_root, Path.GetDirectoryName(_root) ?? "", 0));
            var batch = new List<FileEntry>(512);

            while (pending.Count > 0)
            {
                _ct.ThrowIfCancellationRequested();
                var (current, parent, depth) = pending.Pop();
                var acc = new DirAccumulator
                {
                    Path = current,
                    Parent = parent,
                    Depth = depth
                };
                _data.Map[current] = acc;
                onDirectoryEntered();
                onDirectory(current);

                try
                {
                    var dirInfo = new DirectoryInfo(current);
                    acc.ModifiedUnix = new DateTimeOffset(dirInfo.LastWriteTimeUtc).ToUnixTimeSeconds();

                    foreach (var fileInfo in dirInfo.EnumerateFiles())
                    {
                        _ct.ThrowIfCancellationRequested();
                        if (!fileInfo.Exists) continue;
                        var name = fileInfo.Name;
                        if (IsSkippedFileName(name)) continue;
                        if (!_options.IncludeSystemFolders && IsSystemFolder(current)) continue;

                        FileEntry entry;
                        try
                        {
                            entry = new FileEntry(
                                fileInfo.FullName,
                                current,
                                name,
                                fileInfo.Extension.ToLowerInvariant(),
                                fileInfo.Length,
                                fileInfo.CreationTimeUtc,
                                fileInfo.LastWriteTimeUtc,
                                fileInfo.Attributes);
                        }
                        catch
                        {
                            onError(fileInfo.FullName);
                            continue;
                        }

                        batch.Add(entry);
                        acc.DirectSize += entry.Size;
                        acc.FileCount++;
                        Interlocked.Increment(ref _totalFiles);
                        Interlocked.Add(ref _totalBytes, entry.Size);
                        if (batch.Count >= 512)
                        {
                            onBatch(batch);
                            batch = new List<FileEntry>(512);
                            onProgress(current);
                        }
                    }

                    var children = new List<(string Path, string Parent, int Depth)>();
                    foreach (var childInfo in dirInfo.EnumerateDirectories())
                    {
                        _ct.ThrowIfCancellationRequested();
                        var name = childInfo.Name;
                        if (_options.ExcludedFolderNames.Contains(name)) continue;

                        FileAttributes attrs;
                        try { attrs = childInfo.Attributes; }
                        catch
                        {
                            onError(childInfo.FullName);
                            continue;
                        }

                        if ((attrs & FileAttributes.ReparsePoint) != 0 && !_options.FollowReparsePoints) continue;
                        if (_options.UseDefaultSkippedNames && PathPolicy.ShouldSkipDirectory(childInfo.FullName)) continue;
                        if (!_options.IncludeSystemFolders && IsSystemFolder(childInfo.FullName)) continue;
                        if (depth >= 256) continue;

                        acc.SubdirCount++;
                        children.Add((childInfo.FullName, current, depth + 1));
                    }

                    foreach (var child in children) pending.Push(child);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
                {
                    acc.Accessible = false;
                    onError(current);
                }
            }

            if (batch.Count > 0) onBatch(batch);
            return _data;
        }

        public List<DirectoryRow> BuildDirectoryRows(string root, DirectoryScanData data)
        {
            var rows = new List<DirectoryRow>(data.Map.Count);
            var ordered = data.Map.Values.OrderByDescending(d => d.Path.Length).ToList();
            foreach (var dir in ordered)
            {
                dir.TotalSize = dir.DirectSize;
            }
            foreach (var dir in ordered)
            {
                if (data.Map.TryGetValue(dir.Parent, out var parent) &&
                    !string.Equals(parent.Path, dir.Path, StringComparison.OrdinalIgnoreCase))
                {
                    parent.TotalSize += dir.TotalSize;
                    parent.FileCount += dir.FileCount;
                    parent.SubdirCount += dir.SubdirCount;
                }
            }
            foreach (var dir in data.Map.Values)
            {
                rows.Add(new DirectoryRow(
                    dir.Path,
                    dir.Parent,
                    root,
                    dir.TotalSize,
                    dir.FileCount,
                    dir.SubdirCount,
                    dir.Accessible,
                    dir.ModifiedUnix));
            }
            return rows;
        }

        private bool IsSystemFolder(string path)
        {
            if (PathPolicy.IsHardProtected(path)) return true;
            var windows = PathPolicy.Normalize(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            if (PathPolicy.IsUnder(path, windows)) return true;
            return false;
        }

        private static bool IsSkippedFileName(string name)
        {
            return name is "pagefile.sys" or "hiberfil.sys" or "swapfile.sys" or "DumpStack.log.tmp"
                or "bootmgr" or "BOOTSECT.BAK";
        }
    }
}

public sealed record FolderComputationResult(
    string Path,
    long Bytes,
    long Files,
    long Folders,
    bool Cancelled,
    TimeSpan Duration);

public static class FolderAnalyzer
{
    public static Task<FolderComputationResult> ComputeAsync(
        string path,
        IProgress<(long Files, long Folders, long Bytes, string Current)>? progress,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            var watch = Stopwatch.StartNew();
            long bytes = 0, files = 0, folders = 0;
            var lastReport = Stopwatch.StartNew();
            var stack = new Stack<string>();
            stack.Push(PathPolicy.Normalize(path));
            try
            {
                while (stack.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var current = stack.Pop();
                    folders++;
                    try
                    {
                        var info = new DirectoryInfo(current);
                        foreach (var file in info.EnumerateFiles())
                        {
                            ct.ThrowIfCancellationRequested();
                            try
                            {
                                bytes += file.Length;
                                files++;
                            }
                            catch { }
                            if (lastReport.ElapsedMilliseconds > 200)
                            {
                                lastReport.Restart();
                                progress?.Report((files, folders, bytes, current));
                            }
                        }
                        foreach (var child in info.EnumerateDirectories())
                        {
                            ct.ThrowIfCancellationRequested();
                            try
                            {
                                var attrs = child.Attributes;
                                if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                            }
                            catch { continue; }
                            if (PathPolicy.ShouldSkipDirectory(child.FullName)) continue;
                            stack.Push(child.FullName);
                        }
                    }
                    catch (UnauthorizedAccessException) { }
                    catch (IOException) { }
                    catch (System.Security.SecurityException) { }
                }
            }
            catch (OperationCanceledException)
            {
                return new FolderComputationResult(path, bytes, files, folders, true, watch.Elapsed);
            }
            progress?.Report((files, folders, bytes, path));
            return new FolderComputationResult(path, bytes, files, folders, false, watch.Elapsed);
        }, ct);
    }
}
