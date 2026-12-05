using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace StorageSense.Core;

public static class HashUtil
{
    public const int QuickSampleBytes = 64 * 1024;

    public static string QuickHash(string path, CancellationToken ct = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
        var buffer = new byte[(int)Math.Min(QuickSampleBytes, Math.Max(0, stream.Length))];
        var read = 0;
        while (read < buffer.Length)
        {
            ct.ThrowIfCancellationRequested();
            var n = stream.Read(buffer, read, buffer.Length - read);
            if (n <= 0) break;
            read += n;
        }
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(BitConverter.GetBytes(stream.Length));
        sha.AppendData(buffer, 0, read);
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    public static async Task<string> FullHashAsync(string path, CancellationToken ct = default)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        int n;
        while ((n = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
        {
            sha.AppendData(buffer, 0, n);
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    public static string FullHash(string path, CancellationToken ct = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        int n;
        while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            sha.AppendData(buffer, 0, n);
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }
}

public sealed record DeleteItemResult(string Path, long Size, bool Success, string? Error);

public sealed class DeleteReport
{
    public List<DeleteItemResult> Items { get; } = new();
    public bool UsedRecycleBin { get; init; }
    public long ReclaimedBytes => UsedRecycleBin
        ? 0
        : Items.Where(i => i.Success).Sum(i => i.Size);
    public int Succeeded => Items.Count(i => i.Success);
    public int Failed => Items.Count(i => !i.Success);
    public bool AllSucceeded => Failed == 0;
}

public sealed record DeleteProgress(int Processed, int Total, long BytesReclaimed, string CurrentPath);

public static class FileDeleter
{
    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;
    private const ushort FOF_WANTNUKEWARNING = 0x4000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT fileOp);

    public static Task<DeleteReport> DeleteFilesAsync(
        IReadOnlyList<(string Path, long Size)> files,
        bool useRecycleBin,
        bool allowAutoProtected,
        IProgress<DeleteProgress>? progress,
        CancellationToken ct,
        bool allowHardProtected = false)
    {
        return Task.Run(() => DeleteFilesInternal(files, useRecycleBin, allowAutoProtected, allowHardProtected, progress, ct), ct);
    }

    public static Task<DeleteReport> DeleteDirectoryAsync(
        string directory,
        long knownSize,
        bool useRecycleBin,
        IProgress<DeleteProgress>? progress,
        CancellationToken ct,
        bool allowHardProtected = false)
    {
        return Task.Run(() =>
        {
            var report = new DeleteReport { UsedRecycleBin = useRecycleBin };
            var normalized = PathPolicy.Normalize(directory);
            if (!Directory.Exists(normalized))
            {
                report.Items.Add(new DeleteItemResult(normalized, knownSize, false, "Folder no longer exists."));
                return report;
            }
            if (PathPolicy.IsHardProtected(normalized) && !allowHardProtected && !AppStateUnlock.IsElevated)
            {
                report.Items.Add(new DeleteItemResult(normalized, knownSize, false, "This is a protected system location. Unlock StorageSense to remove protected files."));
                return report;
            }
            bool ok;
            string? error = null;
            if (useRecycleBin)
            {
                ok = SendToRecycleBin(new[] { normalized });
                if (!ok) error = "Windows did not move the folder to the Recycle Bin. Nothing was removed.";
            }
            else
            {
                try
                {
                    Directory.Delete(normalized, recursive: true);
                    ok = true;
                }
                catch (Exception ex)
                {
                    ok = false;
                    error = ex.Message;
                }
            }
            var stillExists = Directory.Exists(normalized);
            var success = ok && !stillExists;
            report.Items.Add(new DeleteItemResult(normalized, knownSize, success,
                success ? null : error ?? "The folder is still present. It may be in use."));
            progress?.Report(new DeleteProgress(1, 1, success ? knownSize : 0, normalized));
            return report;
        }, ct);
    }

    private static DeleteReport DeleteFilesInternal(
        IReadOnlyList<(string Path, long Size)> files,
        bool useRecycleBin,
        bool allowAutoProtected,
        bool allowHardProtected,
        IProgress<DeleteProgress>? progress,
        CancellationToken ct)
    {
        var report = new DeleteReport { UsedRecycleBin = useRecycleBin };
        var candidates = new List<(string Path, long Size)>();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var path = PathPolicy.Normalize(file.Path);
            if (!File.Exists(path))
            {
                report.Items.Add(new DeleteItemResult(path, file.Size, false, "File no longer exists."));
                continue;
            }
            if (PathPolicy.IsHardProtected(path) && !allowHardProtected && !AppStateUnlock.IsElevated)
            {
                report.Items.Add(new DeleteItemResult(path, file.Size, false, "Protected system location - unlock StorageSense to remove protected files."));
                continue;
            }
            if (!allowAutoProtected && !AppStateUnlock.IsElevated && PathPolicy.IsAutoProtected(path))
            {
                report.Items.Add(new DeleteItemResult(path, file.Size, false,
                    "Protected application or system data - unlock StorageSense to remove protected files."));
                continue;
            }
            candidates.Add((path, file.Size));
        }

        if (candidates.Count == 0) return report;

        var longPaths = candidates.Where(c => c.Path.Length >= 255).ToList();
        var shortPaths = candidates.Where(c => c.Path.Length < 255).ToList();

        var batchDeleted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (shortPaths.Count > 0)
        {
            if (useRecycleBin)
            {
                var ok = SendToRecycleBin(shortPaths.Select(c => c.Path).ToArray());
                if (!ok)
                {
                    AppLogger.Instance.Warn("Recycle Bin batch reported an error; verifying each file individually.");
                }
                foreach (var item in shortPaths)
                {
                    if (!File.Exists(item.Path)) batchDeleted.Add(item.Path);
                }
            }
            else
            {
                foreach (var item in shortPaths)
                {
                    try
                    {
                        File.Delete(item.Path);
                        batchDeleted.Add(item.Path);
                    }
                    catch (Exception ex)
                    {
                        report.Items.Add(new DeleteItemResult(item.Path, item.Size, false, ex.Message));
                    }
                }
            }
        }

        foreach (var item in longPaths)
        {
            try
            {
                if (useRecycleBin)
                {
                    if (SendToRecycleBin(new[] { item.Path })) batchDeleted.Add(item.Path);
                }
                else
                {
                    File.Delete(item.Path);
                    batchDeleted.Add(item.Path);
                }
            }
            catch (Exception ex)
            {
                report.Items.Add(new DeleteItemResult(item.Path, item.Size, false, ex.Message));
            }
        }

        foreach (var item in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (batchDeleted.Contains(item.Path) || !File.Exists(item.Path))
            {
                if (report.Items.All(i => !string.Equals(i.Path, item.Path, StringComparison.OrdinalIgnoreCase)))
                {
                    report.Items.Add(new DeleteItemResult(item.Path, item.Size, true, null));
                }
            }
            else if (report.Items.All(i => !string.Equals(i.Path, item.Path, StringComparison.OrdinalIgnoreCase)))
            {
                report.Items.Add(new DeleteItemResult(item.Path, item.Size, false,
                    useRecycleBin
                        ? "Windows could not move this file to the Recycle Bin. It may be in use."
                        : "The file could not be deleted. It may be in use."));
            }
            progress?.Report(new DeleteProgress(report.Items.Count, candidates.Count, report.ReclaimedBytes, item.Path));
        }

        return report;
    }

    private static bool SendToRecycleBin(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return true;
        var from = string.Join('\0', paths) + "\0\0";
        var op = new SHFILEOPSTRUCT
        {
            hwnd = IntPtr.Zero,
            wFunc = FO_DELETE,
            pFrom = from,
            pTo = null,
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI | FOF_WANTNUKEWARNING,
            lpszProgressTitle = null
        };
        try
        {
            var result = SHFileOperation(ref op);
            return result == 0 && !op.fAnyOperationsAborted;
        }
        catch (Exception ex)
        {
            AppLogger.Instance.Error("Recycle Bin operation failed.", ex.Message);
            return false;
        }
    }

    public static bool IsFileLockedForWrite(string path)
    {
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return false;
        }
        catch
        {
            return true;
        }
    }

    public static bool IsFileLockedForDelete(string path)
    {
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch
        {
            return true;
        }
    }
}
