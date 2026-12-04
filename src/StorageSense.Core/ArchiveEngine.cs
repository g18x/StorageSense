using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;
using System.Diagnostics;
using System.Text;

namespace StorageSense.Core;

public static class Crc32
{
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            var value = i;
            for (var bit = 0; bit < 8; bit++)
            {
                value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            }
            table[i] = value;
        }
        return table;
    }

    public static uint ComputeFile(string path, CancellationToken ct = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan);
        var buffer = new byte[1024 * 1024];
        var crc = 0xFFFFFFFFu;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            for (var i = 0; i < read; i++)
            {
                crc = Table[(crc ^ buffer[i]) & 0xFF] ^ (crc >> 8);
            }
        }
        return ~crc;
    }
}

public sealed class ArchiveListingService
{
    public async Task<ArchiveListing> ListAsync(ArchiveSet set, string? password, CancellationToken ct)
    {
        if (set.Format == ArchiveFormat.Rar)
        {
            try
            {
                return await Task.Run(() => ListWithSharpCompress(set, password, ct), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var tools = ToolLocator.Detect();
                if (!string.IsNullOrEmpty(tools.UnRar))
                {
                    var fallback = await ListWithUnRarAsync(set, tools.UnRar!, ct).ConfigureAwait(false);
                    if (fallback.Entries.Count > 0 || fallback.HeaderEncrypted)
                    {
                        fallback.Error ??= ex.Message;
                        return fallback;
                    }
                }
                return FailureListing(ex, "SharpCompress");
            }
        }

        if (set.Format == ArchiveFormat.SevenZip)
        {
            var tools = ToolLocator.Detect();
            if (!string.IsNullOrEmpty(tools.SevenZip))
            {
                var cli = await ListWithSevenZipAsync(set, tools.SevenZip!, ct).ConfigureAwait(false);
                if (cli.Entries.Count > 0 || cli.HeaderEncrypted) return cli;
            }
        }

        return await Task.Run(() => ListWithSharpCompress(set, password, ct), ct).ConfigureAwait(false);
    }

    private static ArchiveListing ListWithSharpCompress(ArchiveSet set, string? password, CancellationToken ct)
    {
        var listing = new ArchiveListing { Engine = "SharpCompress" };
        try
        {
            using var archive = ArchiveFactory.OpenArchive(set.FirstVolumePath,
                new ReaderOptions { Password = password, LeaveStreamOpen = false });
            listing.ListingComplete = archive.IsComplete;
            if (!archive.IsComplete)
            {
                listing.Error = "The archive set is incomplete — one or more volumes are missing.";
            }

            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var relative = entry.Key ?? "";
                var isDirectory = entry.IsDirectory;
                if (!ArchiveNames.IsSafeEntryPath(relative) && !isDirectory)
                {
                    listing.HasUnsafeEntries = true;
                }
                if (!ArchiveNames.IsSafeEntryPath(relative) && isDirectory) continue;

                uint? crc = null;
                var encrypted = entry.IsEncrypted;
                if (!isDirectory)
                {
                    try
                    {
                        var raw = entry.Crc;
                        if (raw != 0) crc = (uint)raw;
                    }
                    catch
                    {
                        crc = null;
                    }
                }
                listing.Entries.Add(new ArchiveEntryInfo(relative, isDirectory ? 0 : entry.Size, crc, isDirectory, encrypted));
                if (encrypted) listing.ContentEncrypted = true;
            }

            if (listing.HasUnsafeEntries)
            {
                listing.ListingComplete = false;
                listing.Error = "The archive contains paths that escape the destination folder. It will not be auto-managed.";
            }
            listing.CrcComparable = !listing.ContentEncrypted;
            if (listing.ContentEncrypted)
            {
                listing.Error ??= "Encrypted content: file names and sizes can be verified, checksums cannot.";
            }
            return listing;
        }
        catch (IncompleteArchiveException ex)
        {
            listing.ListingComplete = false;
            listing.Error = "Archive set is incomplete: " + ex.Message;
            return listing;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (IsPasswordError(ex))
            {
                listing.HeaderEncrypted = true;
                listing.ContentEncrypted = true;
                listing.CrcComparable = false;
                listing.ListingComplete = false;
                listing.Error = "The archive headers are password-protected. WinRAR can still extract it; automatic removal will stay off.";
                return listing;
            }
            throw;
        }
    }

    private static ArchiveListing FailureListing(Exception ex, string engine)
    {
        var listing = new ArchiveListing
        {
            Engine = engine,
            ListingComplete = false,
            CrcComparable = false,
            Error = ex.Message
        };
        if (IsPasswordError(ex))
        {
            listing.HeaderEncrypted = true;
            listing.ContentEncrypted = true;
            listing.Error = "The archive requires a password before its contents can be listed.";
        }
        return listing;
    }

    private static bool IsPasswordError(Exception ex)
    {
        var message = ex.Message + " " + (ex.InnerException?.Message ?? "");
        return message.Contains("password", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("encrypted", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("crypto", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<ArchiveListing> ListWithUnRarAsync(ArchiveSet set, string unrar, CancellationToken ct)
    {
        var listing = new ArchiveListing { Engine = "UnRAR" };
        var psi = new ProcessStartInfo(unrar)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("lt");
        psi.ArgumentList.Add("-p-");
        psi.ArgumentList.Add("-c-");
        psi.ArgumentList.Add(set.FirstVolumePath);

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
            var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            listing = ParseUnRarTechnical(stdout + "\n" + stderr);
            listing.Engine = "UnRAR";
            listing.ListingComplete = listing.Entries.Count > 0 && !IndicatesIncomplete(stdout + " " + stderr);
            if (!listing.ListingComplete && string.IsNullOrWhiteSpace(listing.Error))
            {
                listing.Error = "The archive could not be listed completely.";
            }
            if (IndicatesPassword(stdout + " " + stderr))
            {
                listing.ContentEncrypted = true;
                listing.CrcComparable = false;
                listing.HeaderEncrypted = listing.Entries.Count == 0;
                listing.Error = "The archive is password-protected.";
            }
            if (listingsHaveUnsafePaths(listing))
            {
                listing.HasUnsafeEntries = true;
                listing.ListingComplete = false;
            }
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(true); } catch { }
            throw;
        }
        catch (Exception ex)
        {
            listing.Error = ex.Message;
            listing.ListingComplete = false;
        }
        return listing;
    }

    private static bool listingsHaveUnsafePaths(ArchiveListing listing) =>
        listing.Entries.Any(e => !e.IsDirectory && !ArchiveNames.IsSafeEntryPath(e.RelativePath));

    private static ArchiveListing ParseUnRarTechnical(string output)
    {
        var listing = new ArchiveListing();
        string? name = null;
        string? type = null;
        long size = 0;
        uint? crc = null;

        void Flush()
        {
            if (name is null) return;
            var isDirectory = string.Equals(type, "Directory", StringComparison.OrdinalIgnoreCase);
            var safeName = name.Trim();
            if (ArchiveNames.IsSafeEntryPath(safeName) || isDirectory)
            {
                listing.Entries.Add(new ArchiveEntryInfo(safeName, isDirectory ? 0 : size, crc, isDirectory,
                    listing.ContentEncrypted));
            }
            name = null;
            type = null;
            size = 0;
            crc = null;
        }

        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var trimmed = line.Trim();
            if (trimmed.StartsWith("Name:", StringComparison.OrdinalIgnoreCase))
            {
                Flush();
                name = trimmed[5..].Trim();
            }
            else if (trimmed.StartsWith("Type:", StringComparison.OrdinalIgnoreCase))
            {
                type = trimmed[5..].Trim();
            }
            else if (trimmed.StartsWith("Size:", StringComparison.OrdinalIgnoreCase))
            {
                var value = trimmed[5..].Trim();
                long.TryParse(value, out size);
            }
            else if (trimmed.StartsWith("CRC32:", StringComparison.OrdinalIgnoreCase))
            {
                var value = trimmed[6..].Trim();
                if (uint.TryParse(value, System.Globalization.NumberStyles.HexNumber, null, out var parsed))
                    crc = parsed;
            }
            else if (trimmed.StartsWith("Encrypted", StringComparison.OrdinalIgnoreCase) ||
                     trimmed.Contains("password", StringComparison.OrdinalIgnoreCase))
            {
                listing.ContentEncrypted = true;
                listing.CrcComparable = false;
            }
        }
        Flush();
        return listing;
    }

    private static bool IndicatesIncomplete(string output)
    {
        return output.Contains("Cannot open", StringComparison.OrdinalIgnoreCase) ||
               output.Contains("unexpected end", StringComparison.OrdinalIgnoreCase) ||
               output.Contains("checksum error", StringComparison.OrdinalIgnoreCase) ||
               output.Contains("incomplete", StringComparison.OrdinalIgnoreCase) ||
               output.Contains("next volume", StringComparison.OrdinalIgnoreCase) ||
               output.Contains("missing volume", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IndicatesPassword(string output)
    {
        return output.Contains("password", StringComparison.OrdinalIgnoreCase) ||
               output.Contains("encrypted file", StringComparison.OrdinalIgnoreCase) ||
               output.Contains("encrypted headers", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<ArchiveListing> ListWithSevenZipAsync(ArchiveSet set, string sevenZip, CancellationToken ct)
    {
        var listing = new ArchiveListing { Engine = "7-Zip" };
        var psi = new ProcessStartInfo(sevenZip)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("l");
        psi.ArgumentList.Add("-slt");
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add(set.FirstVolumePath);
        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
            var stdout = await process.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            string? name = null;
            long size = 0;
            var isDir = false;
            var encrypted = false;
            var inEntries = false;
            foreach (var raw in stdout.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (line.StartsWith("----------", StringComparison.Ordinal)) { inEntries = true; continue; }
                if (!inEntries) continue;
                if (line.StartsWith("Path = ", StringComparison.Ordinal))
                {
                    if (name is not null && !isDir)
                    {
                        listing.Entries.Add(new ArchiveEntryInfo(name, size,
                            encrypted ? null : (uint?)null, false, encrypted));
                    }
                    name = line[7..];
                    size = 0;
                    isDir = false;
                    encrypted = false;
                }
                else if (line.StartsWith("Size = ", StringComparison.Ordinal))
                {
                    long.TryParse(line[7..].Trim(), out size);
                }
                else if (line.StartsWith("Folder = ", StringComparison.Ordinal))
                {
                    isDir |= line[9..].Trim() == "+";
                }
                else if (line.StartsWith("Attributes = ", StringComparison.Ordinal))
                {
                    // The DOS attribute flag is the reliable directory marker across
                    // 7-Zip versions; older builds omit "Folder" for root entries.
                    isDir |= line[13..].TrimStart().StartsWith("D", StringComparison.OrdinalIgnoreCase);
                }
                else if (line.StartsWith("Encrypted = ", StringComparison.Ordinal))
                {
                    encrypted = line[12..].Trim() == "+";
                }
            }
            if (name is not null && !isDir)
            {
                listing.Entries.Add(new ArchiveEntryInfo(name, size, null, false, encrypted));
            }
            listing.ListingComplete = listing.Entries.Count > 0;
            listing.ContentEncrypted = listing.Entries.Any(e => e.IsEncrypted);
            listing.CrcComparable = false;
            if (listing.Entries.Count == 0) listing.Error = "7-Zip could not list the archive.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            listing.Error = ex.Message;
            listing.ListingComplete = false;
        }
        return listing;
    }
}

public sealed record FileStamp(long Size, long ModifiedTicks);

public sealed class VerificationResult
{
    public string Folder { get; set; } = "";
    public string StripPrefix { get; set; } = "";
    public ExtractionStatus Status { get; set; } = ExtractionStatus.Unknown;
    public VerificationLevel Level { get; set; }
    public int EntriesTotal { get; set; }
    public int EntriesPresent { get; set; }
    public int EntriesExact { get; set; }
    public int EntriesModified { get; set; }
    public int EntriesMissing { get; set; }
    public int CrcFailures { get; set; }
    public long ExtractedBytes { get; set; }
    public string Summary { get; set; } = "";
    public string? Error { get; set; }
    public Dictionary<string, FileStamp> Snapshot { get; } = new(StringComparer.OrdinalIgnoreCase);
    public TimeSpan Duration { get; set; }
    public bool IsExact => Status == ExtractionStatus.Extracted && Level == VerificationLevel.Checksums;
    public bool IsSizeVerified => Status == ExtractionStatus.Extracted &&
        (Level == VerificationLevel.Checksums || Level == VerificationLevel.Sizes);
}

public sealed record VerificationProgress(
    int FilesChecked,
    int TotalFiles,
    long BytesChecked,
    long TotalBytes,
    string CurrentPath);

public sealed class ExtractionVerifier
{
    public Task<VerificationResult> VerifyAsync(
        ArchiveSet set,
        ArchiveListing listing,
        string folder,
        string stripPrefix,
        bool deep,
        IProgress<VerificationProgress>? progress,
        CancellationToken ct)
    {
        return Task.Run(() => VerifyInternal(set, listing, folder, stripPrefix, deep, progress, ct), ct);
    }

    private VerificationResult VerifyInternal(
        ArchiveSet set,
        ArchiveListing listing,
        string folder,
        string stripPrefix,
        bool deep,
        IProgress<VerificationProgress>? progress,
        CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var result = new VerificationResult { Folder = folder, StripPrefix = stripPrefix };
        var files = listing.Entries
            .Where(e => !e.IsDirectory)
            .Where(e => ArchiveNames.IsSafeEntryPath(e.RelativePath))
            .ToList();
        result.EntriesTotal = files.Count;
        if (files.Count == 0)
        {
            result.Status = ExtractionStatus.Unverifiable;
            result.Summary = "The archive contains no files to verify.";
            result.Duration = watch.Elapsed;
            return result;
        }
        if (!Directory.Exists(folder))
        {
            result.Status = ExtractionStatus.NotExtracted;
            result.Summary = "No extracted folder found.";
            result.Duration = watch.Elapsed;
            return result;
        }

        var presentEntries = new List<(ArchiveEntryInfo Entry, string TargetPath)>();
        var progressClock = Stopwatch.StartNew();
        var checkedCount = 0;
        var foundCount = 0;
        var sizeMismatch = 0;
        long bytesMatched = 0;
        foreach (var entry in files)
        {
            ct.ThrowIfCancellationRequested();
            var relative = StripPrefix(entry.RelativePath, stripPrefix, out var strippedFully);
            if (!strippedFully) continue;
            var target = Path.GetFullPath(Path.Combine(folder, relative));
            if (!PathPolicy.IsUnder(target, folder))
            {
                result.EntriesMissing++;
                continue;
            }

            FileInfo info;
            try
            {
                info = new FileInfo(target);
                if (!info.Exists)
                {
                    result.EntriesMissing++;
                    continue;
                }
            }
            catch
            {
                result.EntriesMissing++;
                continue;
            }

            foundCount++;
            if (info.Length != entry.Size)
            {
                sizeMismatch++;
                continue;
            }

            result.EntriesPresent++;
            result.ExtractedBytes += info.Length;
            bytesMatched += info.Length;
            presentEntries.Add((entry, target));
            result.Snapshot[target] = new FileStamp(info.Length, info.LastWriteTimeUtc.Ticks);
            checkedCount++;
            if (progressClock.ElapsedMilliseconds > 200)
            {
                progressClock.Restart();
                progress?.Report(new VerificationProgress(checkedCount, files.Count, bytesMatched,
                    files.Sum(f => f.Size), target));
            }
        }

        result.EntriesMissing = Math.Max(0, result.EntriesTotal - foundCount);
        var crcChecked = 0;
        var crcMismatches = 0;
        if (deep && result.EntriesPresent > 0)
        {
            var crcCandidates = presentEntries
                .Where(p => p.Entry.Crc.HasValue && !p.Entry.IsEncrypted)
                .ToList();
            var maxParallel = Math.Max(1, Math.Min(2, Environment.ProcessorCount - 1));
            long bytesChecked = 0;
            var crcFailureCount = 0;
            Parallel.ForEach(crcCandidates,
                new ParallelOptions { MaxDegreeOfParallelism = maxParallel, CancellationToken = ct },
                item =>
                {
                    try
                    {
                        var actual = Crc32.ComputeFile(item.TargetPath, ct);
                        Interlocked.Increment(ref crcChecked);
                        if (actual != item.Entry.Crc!.Value)
                        {
                            Interlocked.Increment(ref crcMismatches);
                        }
                        Interlocked.Add(ref bytesChecked, item.Entry.Size);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch
                    {
                        Interlocked.Increment(ref crcFailureCount);
                    }
                });
            result.CrcFailures = crcFailureCount;
        }

        result.EntriesExact = crcChecked - crcMismatches;
        result.EntriesModified = sizeMismatch + crcMismatches;
        if (foundCount == 0)
        {
            result.Status = ExtractionStatus.NotExtracted;
            result.Summary = "A folder exists but none of the archive's files are present in it.";
        }
        else if (foundCount < result.EntriesTotal)
        {
            result.Status = ExtractionStatus.Partial;
            result.Level = VerificationLevel.None;
            result.Summary = $"{foundCount:N0} of {result.EntriesTotal:N0} files found. Extraction looks incomplete.";
        }
        else if (sizeMismatch > 0)
        {
            result.Status = ExtractionStatus.Modified;
            result.Level = VerificationLevel.None;
            result.Summary = $"{sizeMismatch:N0} extracted file(s) changed size after extraction. It will not be auto-managed.";
        }
        else if (crcMismatches > 0)
        {
            result.Status = ExtractionStatus.Modified;
            result.Level = VerificationLevel.None;
            result.Summary = $"{crcMismatches:N0} extracted file(s) differ from the archive. It will not be auto-managed.";
        }
        else if (deep && result.CrcFailures > 0)
        {
            result.Status = ExtractionStatus.Unverifiable;
            result.Level = VerificationLevel.None;
            result.Summary = $"All files are present, but {result.CrcFailures:N0} could not be read for verification.";
        }
        else if (deep && listing.CrcComparable && crcChecked == result.EntriesPresent)
        {
            result.Status = ExtractionStatus.Extracted;
            result.Level = VerificationLevel.Checksums;
            result.Summary = $"All {result.EntriesPresent:N0} files verified with CRC32 checksums.";
        }
        else
        {
            result.Status = ExtractionStatus.Extracted;
            result.Level = VerificationLevel.Sizes;
            result.Summary = listing.ContentEncrypted
                ? $"All {result.EntriesPresent:N0} file names and sizes match. Content is encrypted, so checksums were skipped."
                : $"All {result.EntriesPresent:N0} file names and sizes match. Deep verification not yet run.";
        }

        result.Duration = watch.Elapsed;
        return result;
    }

    private static string StripPrefix(string relativePath, string prefix, out bool fullyStripped)
    {
        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrWhiteSpace(prefix))
        {
            fullyStripped = true;
            return relativePath.Replace('\\', Path.DirectorySeparatorChar)
                .Replace('/', Path.DirectorySeparatorChar);
        }
        var normalizedPrefix = prefix.Replace('\\', '/').Trim('/');
        if (!normalized.StartsWith(normalizedPrefix + "/", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Equals(normalizedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            fullyStripped = false;
            return "";
        }
        var remainder = normalized.Length > normalizedPrefix.Length
            ? normalized[(normalizedPrefix.Length + 1)..]
            : "";
        fullyStripped = true;
        return remainder.Replace('/', Path.DirectorySeparatorChar);
    }

    public static bool RecheckSnapshot(VerificationResult result, out int changed)
    {
        changed = 0;
        foreach (var kv in result.Snapshot)
        {
            try
            {
                var info = new FileInfo(kv.Key);
                if (!info.Exists || info.Length != kv.Value.Size ||
                    info.LastWriteTimeUtc.Ticks != kv.Value.ModifiedTicks)
                {
                    changed++;
                }
            }
            catch
            {
                changed++;
            }
        }
        return changed == 0;
    }

    public static Task<(long ExtraBytes, int ExtraFiles, long TotalBytes, int TotalFiles)> AnalyzeExtrasAsync(
        string folder,
        VerificationResult verification,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            long extraBytes = 0, totalBytes = 0;
            int extraFiles = 0, totalFiles = 0;
            var stack = new Stack<string>();
            stack.Push(folder);
            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var current = stack.Pop();
                try
                {
                    var info = new DirectoryInfo(current);
                    foreach (var file in info.EnumerateFiles())
                    {
                        totalFiles++;
                        totalBytes += file.Length;
                        if (!verification.Snapshot.ContainsKey(file.FullName))
                        {
                            extraFiles++;
                            extraBytes += file.Length;
                        }
                    }
                    foreach (var child in info.EnumerateDirectories())
                    {
                        if ((child.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        stack.Push(child.FullName);
                    }
                }
                catch { }
            }
            return (extraBytes, extraFiles, totalBytes, totalFiles);
        }, ct);
    }
}

public sealed record DestinationCandidate(string Folder, string StripPrefix, double Score);

public static class DestinationLocator
{
    public static IReadOnlyList<DestinationCandidate> Find(ArchiveSet set, ArchiveListing listing)
    {
        var files = listing.Entries
            .Where(e => !e.IsDirectory && ArchiveNames.IsSafeEntryPath(e.RelativePath))
            .ToList();
        if (files.Count == 0) return Array.Empty<DestinationCandidate>();

        var baseName = ArchiveNames.BaseName(set.DisplayName);
        var directory = set.DirectoryPath;
        var candidates = new List<(string Folder, string Strip)>();
        void Add(string folder, string strip)
        {
            if (!Directory.Exists(folder)) return;
            var normalizedFolder = PathPolicy.Normalize(folder);
            if (candidates.Any(c => c.Folder.Equals(normalizedFolder, StringComparison.OrdinalIgnoreCase) &&
                                    c.Strip.Equals(strip, StringComparison.OrdinalIgnoreCase)))
                return;
            candidates.Add((normalizedFolder, strip));
        }

        Add(Path.Combine(directory, baseName), "");
        Add(directory, "");

        var commonRoot = CommonRoot(files);
        if (!string.IsNullOrWhiteSpace(commonRoot))
        {
            Add(Path.Combine(directory, baseName), commonRoot!);
            Add(directory, commonRoot!);
            Add(Path.Combine(directory, commonRoot!), "");
        }

        try
        {
            foreach (var subdir in Directory.EnumerateDirectories(directory).Take(500))
            {
                var name = Path.GetFileName(subdir);
                if (name.StartsWith(baseName + " (", StringComparison.OrdinalIgnoreCase))
                {
                    Add(subdir, "");
                    if (!string.IsNullOrWhiteSpace(commonRoot)) Add(subdir, commonRoot!);
                }
            }
        }
        catch { }

        var scored = new List<DestinationCandidate>();
        var sample = Sample(files, 24);
        foreach (var candidate in candidates)
        {
            var matched = 0;
            var considered = 0;
            foreach (var entry in sample)
            {
                var relative = Strip(entry.RelativePath, candidate.Strip);
                if (relative is null) continue;
                considered++;
                var target = Path.Combine(candidate.Folder, relative);
                try
                {
                    var info = new FileInfo(target);
                    if (info.Exists && info.Length == entry.Size) matched++;
                }
                catch { }
            }
            if (considered == 0) continue;
            var score = (double)matched / considered;
            if (score > 0)
            {
                scored.Add(new DestinationCandidate(candidate.Folder, candidate.Strip, score));
            }
        }

        return scored
            .OrderByDescending(c => c.Score)
            .ThenByDescending(c => c.StripPrefix.Length)
            .Take(6)
            .ToList();
    }

    private static string? Strip(string relative, string prefix)
    {
        var normalized = relative.Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrEmpty(prefix)) return normalized.Replace('/', Path.DirectorySeparatorChar);
        var normalizedPrefix = prefix.Replace('\\', '/').Trim('/');
        if (!normalized.StartsWith(normalizedPrefix + "/", StringComparison.OrdinalIgnoreCase)) return null;
        return normalized[(normalizedPrefix.Length + 1)..].Replace('/', Path.DirectorySeparatorChar);
    }

    private static List<ArchiveEntryInfo> Sample(List<ArchiveEntryInfo> files, int count)
    {
        if (files.Count <= count) return files;
        var result = new List<ArchiveEntryInfo>(count);
        var step = Math.Max(1, files.Count / count);
        for (var i = 0; i < files.Count && result.Count < count; i += step)
        {
            result.Add(files[i]);
        }
        return result;
    }

    private static string? CommonRoot(List<ArchiveEntryInfo> files)
    {
        string? root = null;
        foreach (var file in files)
        {
            var normalized = file.RelativePath.Replace('\\', '/').TrimStart('/');
            var index = normalized.IndexOf('/');
            if (index <= 0) return null;
            var first = normalized[..index];
            if (root is null) root = first;
            else if (!root.Equals(first, StringComparison.OrdinalIgnoreCase)) return null;
        }
        return root;
    }
}

public sealed class ArchiveInspector
{
    private readonly ArchiveListingService _listingService = new();
    private readonly ExtractionVerifier _verifier = new();

    public async Task<ArchiveInspection> InspectAsync(
        ArchiveSet set,
        bool deep,
        string? folderOverride,
        IProgress<VerificationProgress>? progress,
        CancellationToken ct)
    {
        var inspection = new ArchiveInspection { Set = set };
        var listing = await _listingService.ListAsync(set, null, ct).ConfigureAwait(false);
        inspection.Listing = listing;
        inspection.Error = listing.Error;

        if (!set.NamingContiguous)
        {
            inspection.Status = ExtractionStatus.IncompleteSet;
            inspection.Summary = "This archive set has missing volumes. It will never be removed automatically.";
            return inspection;
        }
        if (listing.HeaderEncrypted)
        {
            inspection.Status = ExtractionStatus.PasswordProtected;
            inspection.Summary = "Password-protected archive. WinRAR can extract it, but the extracted result cannot be verified automatically.";
            return inspection;
        }
        if (!listing.ListingComplete)
        {
            inspection.Status = listing.Entries.Count == 0 ? ExtractionStatus.Error : ExtractionStatus.IncompleteSet;
            inspection.Summary = listing.Error ?? "The archive listing is incomplete.";
            return inspection;
        }
        if (listing.HasUnsafeEntries)
        {
            inspection.Status = ExtractionStatus.Error;
            inspection.Summary = "The archive contains unsafe paths and will not be managed.";
            return inspection;
        }
        var fileCount = listing.TotalFiles;
        if (fileCount == 0)
        {
            inspection.Status = ExtractionStatus.Unverifiable;
            inspection.Summary = "No file entries found inside the archive.";
            return inspection;
        }

        List<DestinationCandidate> candidates;
        if (!string.IsNullOrWhiteSpace(folderOverride) && Directory.Exists(folderOverride))
        {
            candidates = new List<DestinationCandidate>
            {
                new(PathPolicy.Normalize(folderOverride), "", 1.0)
            };
        }
        else
        {
            candidates = DestinationLocator.Find(set, listing).ToList();
        }

        if (candidates.Count == 0)
        {
            inspection.Status = ExtractionStatus.NotExtracted;
            inspection.EntriesTotal = (int)fileCount;
            inspection.Summary = "No extracted copy detected yet.";
            return inspection;
        }

        VerificationResult? best = null;
        DestinationCandidate? bestCandidate = null;
        foreach (var candidate in candidates.Take(3))
        {
            ct.ThrowIfCancellationRequested();
            var verification = await _verifier.VerifyAsync(set, listing, candidate.Folder, candidate.StripPrefix,
                deep, progress, ct).ConfigureAwait(false);
            if (best is null || VerificationRank(verification) > VerificationRank(best))
            {
                best = verification;
                bestCandidate = candidate;
                if (verification.IsExact) break;
            }
        }

        if (best is null || bestCandidate is null)
        {
            inspection.Status = ExtractionStatus.NotExtracted;
            inspection.Summary = "No extracted copy detected yet.";
            return inspection;
        }

        inspection.ExtractedFolder = best.Folder;
        inspection.Verification = best;
        inspection.Status = best.Status;
        inspection.Level = best.Level;
        inspection.EntriesTotal = best.EntriesTotal;
        inspection.EntriesPresent = best.EntriesPresent;
        inspection.EntriesExact = best.EntriesExact;
        inspection.ExtractedBytes = best.ExtractedBytes;
        inspection.Summary = best.Summary;
        inspection.Error = best.Error ?? listing.Error;
        if (!set.NamingContiguous || !listing.ListingComplete)
        {
            inspection.Status = ExtractionStatus.IncompleteSet;
        }
        return inspection;
    }

    private static int VerificationRank(VerificationResult result)
    {
        return result.Status switch
        {
            ExtractionStatus.Extracted when result.Level == VerificationLevel.Checksums => 6,
            ExtractionStatus.Extracted => 5,
            ExtractionStatus.Modified => 4,
            ExtractionStatus.Partial => 3,
            ExtractionStatus.Unverifiable => 2,
            ExtractionStatus.NotExtracted => 1,
            _ => 0
        };
    }
}
