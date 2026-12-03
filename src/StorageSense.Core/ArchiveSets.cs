using System.Text.RegularExpressions;

namespace StorageSense.Core;

public static class ArchiveNames
{
    private static readonly Regex PartRar = new(
        @"^(?<base>.+)\.part(?<n>\d+)\.rar$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex OldRarVolume = new(
        @"^(?<base>.+)\.r(?<n>\d{2,3})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SplitNumber = new(
        @"^(?<base>.+)\.(?<ext>7z|zip|rar)\.(?<n>\d{3,4})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SplitZip = new(
        @"^(?<base>.+)\.z(?<n>\d{2,3})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static readonly HashSet<string> SingleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".bz2", ".tbz2", ".xz", ".txz", ".cab"
    };

    public static bool IsArchiveLikeName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        if (PartRar.IsMatch(fileName) || OldRarVolume.IsMatch(fileName) ||
            SplitNumber.IsMatch(fileName) || SplitZip.IsMatch(fileName)) return true;
        var ext = Path.GetExtension(fileName);
        return SingleExtensions.Contains(ext);
    }

    public static string BaseName(string fileName)
    {
        var part = PartRar.Match(fileName);
        if (part.Success) return part.Groups["base"].Value;

        var split = SplitNumber.Match(fileName);
        if (split.Success) return split.Groups["base"].Value;

        var zipSplit = SplitZip.Match(fileName);
        if (zipSplit.Success) return zipSplit.Groups["base"].Value;

        var oldRar = OldRarVolume.Match(fileName);
        if (oldRar.Success) return oldRar.Groups["base"].Value;

        var lower = fileName.ToLowerInvariant();
        foreach (var compound in new[] { ".tar.gz", ".tar.bz2", ".tar.xz", ".tar.zst" })
        {
            if (lower.EndsWith(compound, StringComparison.Ordinal))
            {
                return fileName[..^compound.Length];
            }
        }

        return Path.GetFileNameWithoutExtension(fileName);
    }

    public static ArchiveFormat FormatOf(string fileName)
    {
        var lower = fileName.ToLowerInvariant();
        if (lower.EndsWith(".rar") || PartRar.IsMatch(fileName) || OldRarVolume.IsMatch(fileName) ||
            lower.Contains(".rar.")) return ArchiveFormat.Rar;
        if (lower.EndsWith(".zip") || lower.Contains(".zip.") || SplitZip.IsMatch(fileName))
            return ArchiveFormat.Zip;
        if (lower.EndsWith(".7z") || lower.Contains(".7z.")) return ArchiveFormat.SevenZip;
        if (lower.EndsWith(".tar")) return ArchiveFormat.Tar;
        if (lower.EndsWith(".tar.gz") || lower.EndsWith(".tgz") || lower.EndsWith(".gz")) return ArchiveFormat.GZip;
        if (lower.EndsWith(".tar.bz2") || lower.EndsWith(".tbz2") || lower.EndsWith(".bz2")) return ArchiveFormat.BZip2;
        if (lower.EndsWith(".tar.xz") || lower.EndsWith(".txz") || lower.EndsWith(".xz")) return ArchiveFormat.Xz;
        if (lower.EndsWith(".cab")) return ArchiveFormat.Cab;
        return ArchiveFormat.Unknown;
    }

    public static string PrimaryExtension(string fileName)
    {
        var lower = fileName.ToLowerInvariant();
        if (PartRar.IsMatch(fileName) || OldRarVolume.IsMatch(fileName) || lower.EndsWith(".rar"))
            return ".rar";
        if (SplitNumber.IsMatch(fileName) && lower.Contains(".rar.")) return ".rar";
        if (lower.EndsWith(".zip") || SplitZip.IsMatch(fileName) || lower.Contains(".zip.")) return ".zip";
        if (lower.EndsWith(".7z") || lower.Contains(".7z.")) return ".7z";
        if (lower.EndsWith(".tar.gz") || lower.EndsWith(".tgz") || lower.EndsWith(".gz")) return ".gz";
        if (lower.EndsWith(".tar.bz2") || lower.EndsWith(".tbz2") || lower.EndsWith(".bz2")) return ".bz2";
        if (lower.EndsWith(".tar.xz") || lower.EndsWith(".txz") || lower.EndsWith(".xz")) return ".xz";
        if (lower.EndsWith(".tar")) return ".tar";
        if (lower.EndsWith(".cab")) return ".cab";
        return Path.GetExtension(lower);
    }

    public static bool IsSafeEntryPath(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) return false;
        var normalized = relative.Replace('\\', '/');
        if (normalized.StartsWith('/')) return false;
        if (normalized.Contains(':')) return false;
        foreach (var segment in normalized.Split('/'))
        {
            if (segment == "..") return false;
        }
        return true;
    }
}

public static class ArchiveSetResolver
{
    public static List<ArchiveSet> Resolve(IEnumerable<string> files, ISet<string>? allowedPrimaryExtensions = null)
    {
        var sets = new List<ArchiveSet>();
        var byDirectory = files
            .Where(File.Exists)
            .GroupBy(f => Path.GetDirectoryName(Path.GetFullPath(f))!, StringComparer.OrdinalIgnoreCase);

        foreach (var directoryGroup in byDirectory)
        {
            var directory = directoryGroup.Key;
            var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in directoryGroup)
            {
                var name = Path.GetFileName(path);
                if (!byName.ContainsKey(name)) byName[name] = path;
            }
            var consumed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // name.partN.rar — modern WinRAR multi-volume naming.
            foreach (var (name, path) in byName.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                var match = ArchiveNamesPartMatch(name);
                if (match is null || consumed.Contains(path)) continue;
                var baseName = match.Value.Base;
                var members = new List<(int Number, string Path)>();
                foreach (var (candidate, candidatePath) in byName)
                {
                    var candidateMatch = ArchiveNamesPartMatch(candidate);
                    if (candidateMatch is null) continue;
                    if (!candidateMatch.Value.Base.Equals(baseName, StringComparison.OrdinalIgnoreCase)) continue;
                    members.Add((candidateMatch.Value.Number, candidatePath));
                }
                members = members.OrderBy(m => m.Number).ToList();
                if (members.Count == 0) continue;
                var numbers = members.Select(m => m.Number).ToList();
                var contiguous = numbers[0] == 1 && AreContiguous(numbers, start: 1);
                var first = members.FirstOrDefault(m => m.Number == 1).Path ?? members[0].Path;
                foreach (var member in members) consumed.Add(member.Path);
                sets.Add(new ArchiveSet
                {
                    Id = Path.Combine(directory, baseName + "|part").ToLowerInvariant(),
                    DisplayName = Path.GetFileName(first),
                    DirectoryPath = directory,
                    FirstVolumePath = first,
                    Volumes = members.Select(m => m.Path).ToList(),
                    Extension = ".rar",
                    Format = ArchiveFormat.Rar,
                    NamingContiguous = contiguous
                });
            }

            // Classic name.rar + name.r00 / name.r01 sets.
            foreach (var (name, path) in byName.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (!name.EndsWith(".rar", StringComparison.OrdinalIgnoreCase)) continue;
                if (ArchiveNamesPartMatch(name) is not null) continue;
                if (SplitNumberMatch(name) is not null) continue;
                if (consumed.Contains(path)) continue;
                var baseName = name[..^4];
                var volumes = new List<(int Number, string Path)>();
                foreach (var (candidate, candidatePath) in byName)
                {
                    var volume = ArchiveNamesOldVolumeMatch(candidate);
                    if (volume is null) continue;
                    if (!volume.Value.Base.Equals(baseName, StringComparison.OrdinalIgnoreCase)) continue;
                    volumes.Add((volume.Value.Number, candidatePath));
                }

                if (volumes.Count > 0)
                {
                    volumes = volumes.OrderBy(v => v.Number).ToList();
                    var contiguous = volumes[0].Number == 0 && AreContiguous(volumes.Select(v => v.Number).ToList(), start: 0);
                    var all = new List<string> { path };
                    all.AddRange(volumes.Select(v => v.Path));
                    consumed.Add(path);
                    foreach (var volume in volumes) consumed.Add(volume.Path);
                    sets.Add(new ArchiveSet
                    {
                        Id = Path.Combine(directory, baseName + "|rar").ToLowerInvariant(),
                        DisplayName = name,
                        DirectoryPath = directory,
                        FirstVolumePath = path,
                        Volumes = all,
                        Extension = ".rar",
                        Format = ArchiveFormat.Rar,
                        NamingContiguous = contiguous
                    });
                }
                else
                {
                    consumed.Add(path);
                    sets.Add(SingleSet(directory, path, ArchiveFormat.Rar));
                }
            }

            // Orphan .rNN volumes (the .rar is gone) — visible, never auto-removable.
            foreach (var (name, path) in byName.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                var volume = ArchiveNamesOldVolumeMatch(name);
                if (volume is null || consumed.Contains(path)) continue;
                var baseName = volume.Value.Base;
                if (byName.ContainsKey(baseName + ".rar")) continue;
                var members = byName
                    .Select(kv => (kv.Key, kv.Value, Match: ArchiveNamesOldVolumeMatch(kv.Key)))
                    .Where(x => x.Match is not null && x.Match.Value.Base.Equals(baseName, StringComparison.OrdinalIgnoreCase))
                    .Select(x => (x.Match!.Value.Number, x.Value))
                    .OrderBy(x => x.Number)
                    .ToList();
                if (members.Count == 0) continue;
                foreach (var member in members) consumed.Add(member.Value);
                sets.Add(new ArchiveSet
                {
                    Id = Path.Combine(directory, baseName + "|rarorphan").ToLowerInvariant(),
                    DisplayName = baseName + ".rar",
                    DirectoryPath = directory,
                    FirstVolumePath = members[0].Value,
                    Volumes = members.Select(m => m.Value).ToList(),
                    Extension = ".rar",
                    Format = ArchiveFormat.Rar,
                    NamingContiguous = false
                });
            }

            // name.7z.001 / name.zip.001 / name.rar.001 split sets.
            foreach (var (name, path) in byName.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                var match = SplitNumberMatch(name);
                if (match is null || consumed.Contains(path)) continue;
                var (baseName, ext, _) = match.Value;
                var members = new List<(int Number, string Path)>();
                foreach (var (candidate, candidatePath) in byName)
                {
                    var candidateMatch = SplitNumberMatch(candidate);
                    if (candidateMatch is null) continue;
                    if (!candidateMatch.Value.Base.Equals(baseName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!candidateMatch.Value.Ext.Equals(ext, StringComparison.OrdinalIgnoreCase)) continue;
                    members.Add((candidateMatch.Value.Number, candidatePath));
                }
                members = members.OrderBy(m => m.Number).ToList();
                var numbers = members.Select(m => m.Number).ToList();
                var contiguous = numbers[0] == 1 && AreContiguous(numbers, start: 1);
                var first = members.FirstOrDefault(m => m.Number == 1).Path ?? members[0].Path;
                foreach (var member in members) consumed.Add(member.Path);
                sets.Add(new ArchiveSet
                {
                    Id = Path.Combine(directory, baseName + ext + "|split").ToLowerInvariant(),
                    DisplayName = Path.GetFileName(first),
                    DirectoryPath = directory,
                    FirstVolumePath = first,
                    Volumes = members.Select(m => m.Path).ToList(),
                    Extension = ext,
                    Format = ArchiveNames.FormatOf(baseName + ext),
                    NamingContiguous = contiguous
                });
            }

            // Classic .zip + .z01 split sets.
            foreach (var (name, path) in byName.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                var match = SplitZipMatch(name);
                if (match is null || consumed.Contains(path)) continue;
                var baseName = match.Value.Base;
                var members = new List<(int Number, string Path)>();
                foreach (var (candidate, candidatePath) in byName)
                {
                    var candidateMatch = SplitZipMatch(candidate);
                    if (candidateMatch is null) continue;
                    if (!candidateMatch.Value.Base.Equals(baseName, StringComparison.OrdinalIgnoreCase)) continue;
                    members.Add((candidateMatch.Value.Number, candidatePath));
                }
                members = members.OrderBy(m => m.Number).ToList();
                var zipPath = byName.TryGetValue(baseName + ".zip", out var zp) ? zp : null;
                var volumes = new List<string>();
                if (zipPath is not null) volumes.Add(zipPath);
                volumes.AddRange(members.Select(m => m.Path));
                if (volumes.Count == 0) continue;
                foreach (var volume in volumes) consumed.Add(volume);
                sets.Add(new ArchiveSet
                {
                    Id = Path.Combine(directory, baseName + "|zipsplit").ToLowerInvariant(),
                    DisplayName = baseName + ".zip",
                    DirectoryPath = directory,
                    FirstVolumePath = zipPath ?? volumes[0],
                    Volumes = volumes,
                    Extension = ".zip",
                    Format = ArchiveFormat.Zip,
                    NamingContiguous = members.Count == 0 ||
                        (members[0].Number == 1 && AreContiguous(members.Select(m => m.Number).ToList(), start: 1))
                });
            }

            // Remaining single-file archives.
            foreach (var (name, path) in byName.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (consumed.Contains(path)) continue;
                var ext = Path.GetExtension(name);
                if (!ArchiveNames.SingleExtensions.Contains(ext)) continue;
                if (ArchiveNamesPartMatch(name) is not null) continue;
                consumed.Add(path);
                sets.Add(SingleSet(directory, path, ArchiveNames.FormatOf(name)));
            }
        }

        var filtered = allowedPrimaryExtensions is null || allowedPrimaryExtensions.Count == 0
            ? sets
            : sets.Where(s => allowedPrimaryExtensions.Contains(s.Extension) ||
                              allowedPrimaryExtensions.Contains(Path.GetExtension(s.FirstVolumePath)))
                .ToList();
        return filtered.OrderByDescending(s => s.TotalBytes).ThenBy(s => s.DisplayName).ToList();
    }

    private static ArchiveSet SingleSet(string directory, string path, ArchiveFormat format)
    {
        var name = Path.GetFileName(path);
        return new ArchiveSet
        {
            Id = Path.Combine(directory, name).ToLowerInvariant(),
            DisplayName = name,
            DirectoryPath = directory,
            FirstVolumePath = path,
            Volumes = new List<string> { path },
            Extension = ArchiveNames.PrimaryExtension(name),
            Format = format,
            NamingContiguous = true
        };
    }

    private static bool AreContiguous(IReadOnlyList<int> numbers, int start)
    {
        if (numbers.Count == 0) return false;
        for (var i = 0; i < numbers.Count; i++)
        {
            if (numbers[i] != start + i) return false;
        }
        return true;
    }

    private static (string Base, int Number)? ArchiveNamesPartMatch(string name)
    {
        var match = Regex.Match(name, @"^(?<base>.+)\.part(?<n>\d+)\.rar$",
            RegexOptions.IgnoreCase);
        if (!match.Success) return null;
        return (match.Groups["base"].Value, int.Parse(match.Groups["n"].Value));
    }

    private static (string Base, int Number)? ArchiveNamesOldVolumeMatch(string name)
    {
        var match = Regex.Match(name, @"^(?<base>.+)\.r(?<n>\d{2,3})$", RegexOptions.IgnoreCase);
        if (!match.Success) return null;
        return (match.Groups["base"].Value, int.Parse(match.Groups["n"].Value));
    }

    private static (string Base, string Ext, int Number)? SplitNumberMatch(string name)
    {
        var match = Regex.Match(name, @"^(?<base>.+)\.(?<ext>7z|zip|rar)\.(?<n>\d{3,4})$", RegexOptions.IgnoreCase);
        if (!match.Success) return null;
        return (match.Groups["base"].Value, "." + match.Groups["ext"].Value.ToLowerInvariant(),
            int.Parse(match.Groups["n"].Value));
    }

    private static (string Base, int Number)? SplitZipMatch(string name)
    {
        var match = Regex.Match(name, @"^(?<base>.+)\.z(?<n>\d{2,3})$", RegexOptions.IgnoreCase);
        if (!match.Success) return null;
        return (match.Groups["base"].Value, int.Parse(match.Groups["n"].Value));
    }
}

public sealed class ArchiveScanProgress
{
    public string Phase { get; init; } = "";
    public long FilesScanned { get; init; }
    public long ArchivesFound { get; init; }
    public string CurrentPath { get; init; } = "";
}

public sealed class ArchiveScanner
{
    public Task<IReadOnlyList<ArchiveSet>> DiscoverAsync(
        IReadOnlyList<string> roots,
        IReadOnlySet<string> monitoredExtensions,
        IProgress<ArchiveScanProgress>? progress,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            var files = new List<string>();
            var scanned = 0L;
            var lastReport = DateTime.UtcNow;
            foreach (var root in StorageScanner.NormalizeRoots(roots))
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
                            scanned++;
                            if (!ArchiveNames.IsArchiveLikeName(file.Name)) continue;
                            var primary = ArchiveNames.PrimaryExtension(file.Name);
                            if (!monitoredExtensions.Contains(primary)) continue;
                            files.Add(file.FullName);
                            if ((DateTime.UtcNow - lastReport).TotalMilliseconds > 200)
                            {
                                lastReport = DateTime.UtcNow;
                                progress?.Report(new ArchiveScanProgress
                                {
                                    Phase = "Finding archives",
                                    FilesScanned = scanned,
                                    CurrentPath = current
                                });
                            }
                        }
                        foreach (var child in info.EnumerateDirectories())
                        {
                            if (PathPolicy.ShouldSkipDirectory(child.FullName)) continue;
                            if (PathPolicy.IsHardProtected(child.FullName)) continue;
                            var name = child.Name;
                            if (name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
                                name.Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;
                            try
                            {
                                if ((child.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            }
                            catch { continue; }
                            stack.Push(child.FullName);
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }
            }

            var sets = ArchiveSetResolver.Resolve(files, new HashSet<string>(monitoredExtensions, StringComparer.OrdinalIgnoreCase));
            progress?.Report(new ArchiveScanProgress
            {
                Phase = "Completed",
                FilesScanned = scanned,
                ArchivesFound = sets.Count
            });
            return (IReadOnlyList<ArchiveSet>)sets;
        }, ct);
    }
}
