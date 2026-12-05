using System.Collections.Concurrent;
using System.Diagnostics;

namespace StorageSense.Core;

public sealed class DuplicateFinder
{
    private readonly IndexDatabase _database;

    public DuplicateFinder(IndexDatabase database)
    {
        _database = database;
    }

    public static IReadOnlyList<FileEntry> SelectSafeDeletionCandidates(DuplicateGroup group)
    {
        if (group.Files.Count < 2) return Array.Empty<FileEntry>();
        var ordered = group.Files
            .OrderBy(f => PathPolicy.IsAutoProtected(f.Path))
            .ThenBy(f => f.ModifiedUtc)
            .ThenBy(f => f.Path.Length)
            .ToList();
        var keeper = ordered[0];
        return ordered
            .Skip(1)
            .Where(f => !PathPolicy.IsAutoProtected(f.Path))
            .ToList();
    }

    /// <summary>
    /// Elevated-plan variant: keeps the most system-critical copy (hard-protected
    /// first, then auto-protected) and offers every other copy for removal, so the
    /// files that look like they belong to Windows are the ones left on disk.
    /// </summary>
    public static IReadOnlyList<FileEntry> SelectElevatedDeletionCandidates(DuplicateGroup group)
    {
        if (group.Files.Count < 2) return Array.Empty<FileEntry>();
        var ordered = group.Files
            .OrderByDescending(f => PathPolicy.IsHardProtected(f.Path))
            .ThenByDescending(f => PathPolicy.IsAutoProtected(f.Path))
            .ThenBy(f => f.Path.Length)
            .ThenBy(f => f.ModifiedUtc)
            .ToList();
        return ordered.Skip(1).ToList();
    }

    public Task<DuplicateScanResult> ScanAsync(
        DuplicateScanOptions options,
        IProgress<DuplicateScanProgress>? progress,
        CancellationToken ct)
    {
        return Task.Run(() => ScanInternal(options, progress, ct), ct);
    }

    private DuplicateScanResult ScanInternal(
        DuplicateScanOptions options,
        IProgress<DuplicateScanProgress>? progress,
        CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var result = new DuplicateScanResult();
        var roots = StorageScanner.NormalizeRoots(options.Roots);
        var errors = 0L;

        progress?.Report(new DuplicateScanProgress { Phase = "Discovering files" });
        var bySize = new Dictionary<long, List<FileEntry>>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long scanned = 0;

        foreach (var root in roots)
        {
            ct.ThrowIfCancellationRequested();
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var current = stack.Pop();
                try
                {
                    var info = new DirectoryInfo(current);
                    foreach (var file in info.EnumerateFiles())
                    {
                        ct.ThrowIfCancellationRequested();
                        FileEntry entry;
                        try
                        {
                            if (file.Length < options.MinSizeBytes) continue;
                            if (file.Length == 0) continue;
                            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            if (!options.IncludeProtectedPaths && PathPolicy.IsHardProtected(file.FullName)) continue;
                            entry = new FileEntry(
                                file.FullName,
                                current,
                                file.Name,
                                file.Extension.ToLowerInvariant(),
                                file.Length,
                                file.CreationTimeUtc,
                                file.LastWriteTimeUtc,
                                file.Attributes);
                        }
                        catch
                        {
                            errors++;
                            continue;
                        }

                        var normalizedPath = PathPolicy.Normalize(entry.Path);
                        if (!seenPaths.Add(normalizedPath)) continue;

                        if (!bySize.TryGetValue(entry.Size, out var list))
                        {
                            list = new List<FileEntry>();
                            bySize[entry.Size] = list;
                        }
                        list.Add(entry);
                        scanned++;
                        if (scanned % 500 == 0)
                        {
                            progress?.Report(new DuplicateScanProgress
                            {
                                Phase = "Discovering files",
                                FilesScanned = scanned,
                                CurrentPath = current
                            });
                        }
                    }

                    foreach (var child in info.EnumerateDirectories())
                    {
                        try
                        {
                            if ((child.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        }
                        catch { continue; }
                        var name = child.Name;
                        if (name.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("Windows", StringComparison.OrdinalIgnoreCase) && !options.IncludeProtectedPaths)
                        {
                            continue;
                        }
                        if (PathPolicy.ShouldSkipDirectory(child.FullName)) continue;
                        stack.Push(child.FullName);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { errors++; }
            }
        }

        var candidateGroups = bySize.Values.Where(list => list.Count > 1).ToList();
        var candidateCount = candidateGroups.Sum(g => g.Count);
        progress?.Report(new DuplicateScanProgress
        {
            Phase = "Fingerprinting candidates",
            FilesScanned = scanned,
            TotalFiles = scanned,
            TotalToHash = candidateCount
        });

        var cache = _database.LoadHashCache();
        var cacheUpdates = new ConcurrentBag<(string Path, long Size, long Modified, string Hash)>();
        var quickHashes = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        long hashedCounter = 0;
        var progressClock = Stopwatch.StartNew();

        foreach (var group in candidateGroups)
        {
            ct.ThrowIfCancellationRequested();
            Parallel.ForEach(
                group,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Max(1, options.MaxParallelHashing),
                    CancellationToken = ct
                },
                file =>
                {
                    try
                    {
                        var quick = HashUtil.QuickHash(file.Path, ct);
                        quickHashes[file.Path] = quick;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Interlocked.Increment(ref errors);
                    }
                    var done = Interlocked.Increment(ref hashedCounter);
                    if (progressClock.ElapsedMilliseconds > 150)
                    {
                        progressClock.Restart();
                        progress?.Report(new DuplicateScanProgress
                        {
                            Phase = "Fingerprinting candidates",
                            FilesScanned = scanned,
                            TotalFiles = scanned,
                            FilesHashed = done,
                            TotalToHash = candidateCount
                        });
                    }
                });
        }

        var quickGroups = candidateGroups
            .SelectMany(group => group
                .Where(f => quickHashes.ContainsKey(f.Path))
                .GroupBy(f => quickHashes[f.Path])
                .Where(g => g.Count() > 1)
                .Select(g => g.ToList()))
            .ToList();

        var fullCandidates = quickGroups.SelectMany(g => g).ToList();
        var fullHashes = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        long fullDone = 0;
        progress?.Report(new DuplicateScanProgress
        {
            Phase = "Verifying contents",
            FilesScanned = scanned,
            TotalFiles = scanned,
            FilesHashed = fullCandidates.Count(f => cache.ContainsKey(f.Path) &&
                cache[f.Path].Size == f.Size && cache[f.Path].Modified == f.ModifiedUtc.Ticks),
            TotalToHash = fullCandidates.Count
        });

        foreach (var group in quickGroups)
        {
            ct.ThrowIfCancellationRequested();
            var needsHash = group.Where(f =>
            {
                if (cache.TryGetValue(f.Path, out var cached) &&
                    cached.Size == f.Size && cached.Modified == f.ModifiedUtc.Ticks &&
                    !string.IsNullOrWhiteSpace(cached.Hash))
                {
                    fullHashes[f.Path] = cached.Hash;
                    return false;
                }
                return true;
            }).ToList();

            Parallel.ForEach(
                needsHash,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Max(1, options.MaxParallelHashing),
                    CancellationToken = ct
                },
                file =>
                {
                    try
                    {
                        var hash = HashUtil.FullHash(file.Path, ct);
                        fullHashes[file.Path] = hash;
                        cacheUpdates.Add((file.Path, file.Size, file.ModifiedUtc.Ticks, hash));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Interlocked.Increment(ref errors);
                    }
                    var done = Interlocked.Increment(ref fullDone);
                    if (progressClock.ElapsedMilliseconds > 150)
                    {
                        progressClock.Restart();
                        progress?.Report(new DuplicateScanProgress
                        {
                            Phase = "Verifying contents",
                            FilesScanned = scanned,
                            TotalFiles = scanned,
                            FilesHashed = done,
                            TotalToHash = fullCandidates.Count
                        });
                    }
                });
        }

        foreach (var group in quickGroups)
        {
            foreach (var hashGroup in group
                         .Where(f => fullHashes.ContainsKey(f.Path))
                         .GroupBy(f => fullHashes[f.Path])
                         .Where(g => g.Count() > 1))
            {
                var files = hashGroup.OrderBy(f => f.Path).ToList();
                result.Groups.Add(new DuplicateGroup
                {
                    Hash = hashGroup.Key,
                    Size = files[0].Size,
                    Files = files
                });
            }
        }

        result.Groups.Sort((a, b) => b.ReclaimableBytes.CompareTo(a.ReclaimableBytes));
        result.FilesHashed = fullHashes.Count;
        result.Errors = errors;
        result.Duration = watch.Elapsed;

        try
        {
            _database.SaveHashCache(cacheUpdates.ToList());
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Warn("Could not persist hash cache.", ex.Message);
        }

        progress?.Report(new DuplicateScanProgress
        {
            Phase = "Completed",
            FilesScanned = scanned,
            TotalFiles = scanned,
            GroupsFound = result.Groups.Count,
            ReclaimableBytes = result.ReclaimableBytes
        });
        return result;
    }
}
