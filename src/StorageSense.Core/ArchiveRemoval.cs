using System.Diagnostics;

namespace StorageSense.Core;

public sealed record ArchiveFingerprint(string Signature, IReadOnlyList<(string Path, long Size, long ModifiedTicks)> Volumes);

public static class ArchiveGuard
{
    public static ArchiveFingerprint Capture(ArchiveSet set)
    {
        var parts = new List<(string Path, long Size, long ModifiedTicks)>();
        var signature = new System.Text.StringBuilder();
        foreach (var volume in set.Volumes.OrderBy(v => v, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var info = new FileInfo(volume);
                if (!info.Exists) continue;
                parts.Add((info.FullName, info.Length, info.LastWriteTimeUtc.Ticks));
                signature.Append(info.FullName.ToLowerInvariant()).Append('|')
                    .Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append(';');
            }
            catch { }
        }
        return new ArchiveFingerprint(signature.ToString(), parts);
    }

    public static string Signature(ArchiveSet set) => Capture(set).Signature;

    public static bool HasDownloadMarkers(ArchiveSet set)
    {
        var parent = set.DirectoryPath;
        if (!Directory.Exists(parent)) return true;
        var baseName = ArchiveNames.BaseName(set.DisplayName);
        try
        {
            foreach (var file in Directory.EnumerateFiles(parent, baseName + "*").Take(500))
            {
                var name = Path.GetFileName(file);
                var lower = name.ToLowerInvariant();
                if (lower.EndsWith(".part") || lower.EndsWith(".crdownload") ||
                    lower.EndsWith(".download") || lower.EndsWith(".opdownload") ||
                    lower.EndsWith(".partial") || lower.EndsWith(".tmp") || lower.EndsWith(".!ut"))
                {
                    return true;
                }
            }
            foreach (var volume in set.Volumes)
            {
                foreach (var suffix in new[] { ".part", ".crdownload", ".download", ".opdownload", ".partial", ".tmp" })
                {
                    if (File.Exists(volume + suffix)) return true;
                }
            }
        }
        catch { }
        return false;
    }

    public static bool VolumesIdle(ArchiveSet set, TimeSpan minimumQuietAge, out string? blocker)
    {
        blocker = null;
        if (set.Volumes.Count == 0)
        {
            blocker = "The archive has no volumes.";
            return false;
        }
        var now = DateTime.UtcNow;
        foreach (var volume in set.Volumes)
        {
            try
            {
                var info = new FileInfo(volume);
                if (!info.Exists)
                {
                    blocker = $"Missing volume: {volume}";
                    return false;
                }
                if (now - info.LastWriteTimeUtc < minimumQuietAge)
                {
                    blocker = "The archive was modified moments ago.";
                    return false;
                }
                using var _ = new FileStream(volume, FileMode.Open, FileAccess.Read, FileShare.None);
            }
            catch (Exception ex)
            {
                blocker = $"Archive volume is in use: {Path.GetFileName(volume)} ({ex.GetType().Name})";
                return false;
            }
        }
        return true;
    }

    public static bool ExtractorsTouchSet(
        ArchiveSet set,
        string? destination,
        IReadOnlyList<ExtractorActivity> activities,
        out ExtractorActivity? match)
    {
        match = null;
        foreach (var activity in activities)
        {
            if (activity.ArchivePath is not null &&
                set.Volumes.Any(v => string.Equals(PathPolicy.Normalize(v), PathPolicy.Normalize(activity.ArchivePath),
                    StringComparison.OrdinalIgnoreCase)))
            {
                match = activity;
                return true;
            }
            if (destination is not null && activity.DestinationPath is not null &&
                PathPolicy.IsUnder(activity.DestinationPath, destination))
            {
                match = activity;
                return true;
            }
        }
        return false;
    }

    public static bool FingerprintMatches(ArchiveFingerprint previous, ArchiveSet set)
    {
        var current = Capture(set);
        if (!string.Equals(previous.Signature, current.Signature, StringComparison.Ordinal)) return false;
        return current.Volumes.Count == previous.Volumes.Count;
    }

    public static string DescribeVolumes(ArchiveSet set) =>
        string.Join("|", set.Volumes);
}

public sealed class RemovalOutcome
{
    public bool Removed { get; set; }
    public string Message { get; set; } = "";
    public long ArchiveBytes { get; set; }
    public long RecoveredBytes { get; set; }
    public ArchiveInspection? Inspection { get; set; }
    public DeleteReport? Report { get; set; }
    public string? BlockReason { get; set; }
    public bool MovedToRecycleBin => Report?.UsedRecycleBin == true;
}

public sealed class ArchiveRemovalService
{
    public async Task<RemovalOutcome> RemoveAsync(
        ArchiveSet set,
        string? folderOverride,
        bool allowSizeOnly,
        bool allowAutoProtected,
        bool useRecycleBin,
        IProgress<VerificationProgress>? progress,
        CancellationToken ct)
    {
        var outcome = new RemovalOutcome();
        if (!set.NamingContiguous)
        {
            outcome.Message = "This archive set is missing volumes. Nothing was removed.";
            outcome.BlockReason = "incomplete-set";
            return outcome;
        }
        if (ArchiveGuard.HasDownloadMarkers(set))
        {
            outcome.Message = "A download still looks active for this archive. Nothing was removed.";
            outcome.BlockReason = "downloading";
            return outcome;
        }

        var before = ArchiveGuard.Capture(set);
        if (before.Volumes.Count != set.Volumes.Count || before.Volumes.Count == 0)
        {
            outcome.Message = "One or more archive volumes disappeared or changed. Nothing was removed.";
            outcome.BlockReason = "volumes-changed";
            return outcome;
        }

        var inspector = new ArchiveInspector();
        var inspection = await inspector.InspectAsync(set, deep: true,
            string.IsNullOrWhiteSpace(folderOverride) ? null : folderOverride, progress, ct).ConfigureAwait(false);
        outcome.Inspection = inspection;
        outcome.ArchiveBytes = set.TotalBytes;

        if (inspection.Status != ExtractionStatus.Extracted)
        {
            outcome.Message = inspection.Summary + " The archive was left in place.";
            outcome.BlockReason = inspection.Status.ToString();
            return outcome;
        }
        if (inspection.Level == VerificationLevel.Sizes && !allowSizeOnly)
        {
            outcome.Message = "Only names and sizes were verified. Automatic removal is configured to require checksum verification.";
            outcome.BlockReason = "size-only";
            return outcome;
        }
        if (inspection.Level is not (VerificationLevel.Checksums or VerificationLevel.Sizes))
        {
            outcome.Message = "Verification was not strong enough to remove the archive.";
            outcome.BlockReason = "verification";
            return outcome;
        }
        if (string.IsNullOrWhiteSpace(inspection.ExtractedFolder) ||
            !Directory.Exists(inspection.ExtractedFolder))
        {
            outcome.Message = "The extracted folder is not accessible. Nothing was removed.";
            outcome.BlockReason = "destination-missing";
            return outcome;
        }
        if (inspection.Verification is null)
        {
            outcome.Message = "No verification snapshot was available. Nothing was removed.";
            outcome.BlockReason = "no-snapshot";
            return outcome;
        }

        if (!ExtractionVerifier.RecheckSnapshot(inspection.Verification, out var changed))
        {
            outcome.Message = $"{changed:N0} extracted file(s) changed after verification. Nothing was removed.";
            outcome.BlockReason = "extracted-modified";
            return outcome;
        }

        if (!ArchiveGuard.FingerprintMatches(before, set))
        {
            outcome.Message = "The archive changed during verification. Nothing was removed.";
            outcome.BlockReason = "archive-changed";
            return outcome;
        }

        IReadOnlyList<ExtractorActivity> activities;
        try
        {
            activities = await Task.Run(() => new ExtractionProcessMonitor().GetActivities(), ct).ConfigureAwait(false);
        }
        catch
        {
            activities = Array.Empty<ExtractorActivity>();
        }
        if (ArchiveGuard.ExtractorsTouchSet(set, inspection.ExtractedFolder, activities, out var activity))
        {
            outcome.Message = $"An extraction tool is still using this archive ({activity!.ProcessName}). Nothing was removed.";
            outcome.BlockReason = "extracting";
            return outcome;
        }

        if (!ArchiveGuard.VolumesIdle(set, TimeSpan.FromSeconds(3), out var idleBlocker))
        {
            outcome.Message = (idleBlocker ?? "The archive is in use.") + " Nothing was removed.";
            outcome.BlockReason = "in-use";
            return outcome;
        }

        if (PathPolicy.IsHardProtected(set.FirstVolumePath) && !AppStateUnlock.IsElevated)
        {
            outcome.Message = "This archive is in a protected system location. Nothing was removed.";
            outcome.BlockReason = "protected";
            return outcome;
        }

        var volumes = set.Volumes
            .Where(File.Exists)
            .Select(v => (Path: v, Size: new FileInfo(v).Length))
            .ToList();
        if (volumes.Count != set.Volumes.Count)
        {
            outcome.Message = "One or more volumes vanished before deletion. Nothing was removed.";
            outcome.BlockReason = "volumes-changed";
            return outcome;
        }

        var report = await FileDeleter.DeleteFilesAsync(volumes, useRecycleBin, allowAutoProtected,
            progress: null, ct).ConfigureAwait(false);
        outcome.Report = report;
        if (report.AllSucceeded)
        {
            outcome.Removed = true;
            outcome.ArchiveBytes = volumes.Sum(v => v.Size);
            outcome.RecoveredBytes = useRecycleBin ? 0 : outcome.ArchiveBytes;
            outcome.Message = useRecycleBin
                ? $"Moved {volumes.Count} archive file(s) to the Recycle Bin. Empty the bin to free {Format.Bytes(outcome.ArchiveBytes)}."
                : $"Removed {volumes.Count} archive file(s) and reclaimed {Format.Bytes(outcome.ArchiveBytes)}.";
            AppLogger.Instance.Info("Archive removed after verification", outcome.Message + " " + set.DisplayName);
        }
        else
        {
            var failed = report.Items.Where(i => !i.Success).Select(i => i.Error).FirstOrDefault();
            outcome.Message = $"Removal was incomplete. {report.Failed} file(s) could not be removed. {failed}";
            outcome.BlockReason = "delete-failed";
            AppLogger.Instance.Warn("Archive removal failed", outcome.Message);
        }
        return outcome;
    }
}

public sealed class ExtractedCopyRemovalResult
{
    public bool Removed { get; set; }
    public long Bytes { get; set; }
    public string Message { get; set; } = "";
    public DeleteReport? Report { get; set; }
}

public static class ExtractedCopyRemover
{
    public static async Task<ExtractedCopyRemovalResult> RemoveAsync(
        ArchiveInspection inspection,
        bool useRecycleBin,
        CancellationToken ct)
    {
        var result = new ExtractedCopyRemovalResult();
        var folder = inspection.ExtractedFolder;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            result.Message = "The extracted folder is gone.";
            return result;
        }
        if ((PathPolicy.IsHardProtected(folder) && !AppStateUnlock.IsElevated) ||
            PathPolicy.Normalize(folder).Length <= 4)
        {
            result.Message = "That folder is protected and cannot be removed here.";
            return result;
        }
        var analysis = await ExtractionVerifier.AnalyzeExtrasAsync(folder, inspection.Verification ??
            new VerificationResult(), ct).ConfigureAwait(false);
        result.Bytes = analysis.TotalBytes;
        var report = await FileDeleter.DeleteDirectoryAsync(folder, analysis.TotalBytes, useRecycleBin,
            null, ct).ConfigureAwait(false);
        result.Report = report;
        if (report.AllSucceeded)
        {
            result.Removed = true;
            result.Message = useRecycleBin
                ? $"Moved the extracted folder to the Recycle Bin ({Format.Bytes(analysis.TotalBytes)})."
                : $"Removed the extracted folder and reclaimed {Format.Bytes(analysis.TotalBytes)}.";
            AppLogger.Instance.Info("Extracted copy removed manually", folder);
        }
        else
        {
            result.Message = report.Items.FirstOrDefault(i => !i.Success)?.Error ??
                             "The extracted folder could not be removed.";
        }
        return result;
    }
}

public static class Format
{
    public static string Bytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB", "PB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : $"{value:0.#} {units[unit]}";
    }

    public static string Count(long count) => count.ToString("N0");
}
