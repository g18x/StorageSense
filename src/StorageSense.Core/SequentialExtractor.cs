using System.Diagnostics;
using System.Security.Cryptography;
using SharpCompress.Archives;
using SharpCompress.Common;

namespace StorageSense.Core;

public sealed class SequentialExtractionProgress
{
    public string Phase { get; init; } = "";
    public string CurrentEntry { get; init; } = "";
    public int EntriesDone { get; init; }
    public int EntriesTotal { get; init; }
    public long BytesExtracted { get; init; }
    public long BytesTotal { get; init; }
}

public sealed class SequentialExtractionResult
{
    public bool Success { get; set; }
    public bool ArchiveDeleted { get; set; }
    public string Message { get; set; } = "";
    public string Destination { get; set; } = "";
    public int EntriesExtracted { get; set; }
    public int EntriesTotal { get; set; }
    public long BytesExtracted { get; set; }
}

public static class SequentialExtractor
{
    public static async Task<SequentialExtractionResult> ExtractAsync(
        ArchiveInspection inspection,
        string destination,
        bool deleteArchiveAfterVerified,
        bool useRecycleBin,
        IProgress<SequentialExtractionProgress>? progress,
        CancellationToken ct)
    {
        var result = new SequentialExtractionResult { Destination = destination };
        if (inspection.Listing is null || inspection.Listing.Entries.Count == 0)
        {
            result.Message = "The archive listing is unavailable. Scan the archive first.";
            return result;
        }
        if (inspection.Set.NamingContiguous == false)
        {
            result.Message = "The archive set is incomplete. Nothing was extracted.";
            return result;
        }

        Directory.CreateDirectory(destination);
        var entries = inspection.Listing.Entries
            .Where(e => !string.IsNullOrWhiteSpace(e.RelativePath))
            .OrderBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
        result.EntriesTotal = entries.Count;

        var extracted = 0;
        var bytes = 0L;
        var totalBytes = entries.Sum(e => Math.Max(0, e.Size));

        try
        {
            await Task.Run(() =>
            {
                using var archive = ArchiveFactory.OpenArchive(inspection.Set.FirstVolumePath);
                var lookup = archive.Entries
                    .Where(e => !e.IsDirectory)
                    .ToDictionary(e => NormalizeEntryKey(e.Key), e => e, StringComparer.OrdinalIgnoreCase);

                foreach (var entry in entries)
                {
                    ct.ThrowIfCancellationRequested();
                    var key = NormalizeEntryKey(entry.RelativePath);
                    if (!lookup.TryGetValue(key, out var arcEntry))
                    {
                        // Some formats report directory entries differently; skip missing dir marker.
                        if (entry.RelativePath.EndsWith("/") || entry.RelativePath.EndsWith("\\"))
                            continue;
                        throw new InvalidOperationException($"Archive entry not found: {entry.RelativePath}");
                    }

                    var outPath = SafeOutputPath(destination, entry.RelativePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);

                    progress?.Report(new SequentialExtractionProgress
                    {
                        Phase = "Extracting",
                        CurrentEntry = entry.RelativePath,
                        EntriesDone = extracted,
                        EntriesTotal = entries.Count,
                        BytesExtracted = bytes,
                        BytesTotal = totalBytes
                    });

                    if (File.Exists(outPath)) File.Delete(outPath);
                    arcEntry.WriteToFile(outPath, new ExtractionOptions { ExtractFullPath = false, Overwrite = true });

                    VerifyExtractedFile(outPath, entry);
                    extracted++;
                    bytes += Math.Max(0, entry.Size);

                    progress?.Report(new SequentialExtractionProgress
                    {
                        Phase = "Verified",
                        CurrentEntry = entry.RelativePath,
                        EntriesDone = extracted,
                        EntriesTotal = entries.Count,
                        BytesExtracted = bytes,
                        BytesTotal = totalBytes
                    });
                }
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            result.Message = "Sequential extraction cancelled. Files already verified were kept; the source archive was not deleted.";
            result.EntriesExtracted = extracted;
            result.BytesExtracted = bytes;
            return result;
        }
        catch (Exception ex)
        {
            result.Message = "Sequential extraction stopped: " + ex.Message + " The source archive was kept.";
            result.EntriesExtracted = extracted;
            result.BytesExtracted = bytes;
            return result;
        }

        result.EntriesExtracted = extracted;
        result.BytesExtracted = bytes;

        if (deleteArchiveAfterVerified)
        {
            var removal = await new ArchiveRemovalService().RemoveAsync(
                inspection.Set,
                destination,
                allowSizeOnly: false,
                allowAutoProtected: AppStateUnlock.IsUnlocked,
                useRecycleBin: useRecycleBin,
                progress: null,
                ct).ConfigureAwait(false);
            result.ArchiveDeleted = removal.Removed;
            result.Success = removal.Removed;
            result.Message = removal.Removed
                ? $"Extracted and verified {extracted:N0} entries, then removed the source archive. {removal.Message}"
                : $"Extracted and verified {extracted:N0} entries. Source archive kept: {removal.Message}";
            return result;
        }

        result.Success = true;
        result.Message = $"Extracted and verified {extracted:N0} entries to {destination}.";
        return result;
    }

    private static string NormalizeEntryKey(string? key)
    {
        return (key ?? string.Empty).Replace('\\', '/').TrimStart('/');
    }

    private static string SafeOutputPath(string destination, string relativePath)
    {
        var clean = relativePath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(destination, clean));
        var destFull = Path.GetFullPath(destination);
        if (!full.StartsWith(destFull, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Archive entry escapes destination: " + relativePath);
        return full;
    }

    private static void VerifyExtractedFile(string path, ArchiveEntryInfo expected)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new IOException("Extracted file missing: " + path);
        if (expected.Size >= 0 && info.Length != expected.Size)
            throw new IOException($"Size mismatch for {Path.GetFileName(path)}: expected {expected.Size}, got {info.Length}.");

        if (expected.Crc.HasValue)
        {
            var actual = Crc32(path);
            if (actual != expected.Crc.Value)
                throw new IOException($"CRC mismatch for {Path.GetFileName(path)}.");
        }
    }

    private static uint Crc32(string path)
    {
        // CRC32 is used by ZIP; SharpCompress exposes expected CRC. Compute locally.
        var table = Crc32Table.Value;
        uint crc = 0xFFFFFFFF;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1024 * 1024, FileOptions.SequentialScan);
        var buffer = new byte[1024 * 1024];
        int n;
        while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (var i = 0; i < n; i++)
                crc = (crc >> 8) ^ table[(crc ^ buffer[i]) & 0xFF];
        }
        return ~crc;
    }

    private static readonly Lazy<uint[]> Crc32Table = new(() =>
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var j = 0; j < 8; j++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    });
}

// Minimal bridge because Core cannot see AppState. Set by app startup.
public static class AppStateUnlock
{
    public static volatile bool IsUnlocked;

    // Elevated mode: every protected-path check is bypassed. Only the app
    // toggles this, and only after a confirmation plus a password re-entry.
    public static volatile bool IsElevated;
}
