namespace StorageSense.Core;

public enum FileCategory
{
    Images,
    Video,
    Audio,
    Documents,
    Archives,
    Installers,
    Code,
    Other
}

public static class FileCategories
{
    private static readonly HashSet<string> Images = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".tif", ".tiff", ".heic", ".heif",
        ".svg", ".psd", ".ai", ".raw", ".cr2", ".cr3", ".nef", ".arw", ".dng", ".ico"
    };

    private static readonly HashSet<string> Video = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".m4v", ".mpg", ".mpeg",
        ".ts", ".mts", ".m2ts", ".3gp", ".vob", ".ogv"
    };

    private static readonly HashSet<string> Audio = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".flac", ".aac", ".ogg", ".m4a", ".wma", ".opus", ".aiff", ".alac", ".mid", ".midi"
    };

    private static readonly HashSet<string> Documents = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".md", ".rtf",
        ".csv", ".odt", ".ods", ".odp", ".epub", ".mobi", ".pages", ".numbers", ".key", ".log"
    };

    private static readonly HashSet<string> Archives = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".tar", ".gz", ".bz2", ".xz", ".tgz", ".tbz2", ".txz",
        ".cab", ".z", ".lz", ".lzma", ".zst", ".iso", ".img", ".001", ".r00", ".part1"
    };

    private static readonly HashSet<string> Installers = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msix", ".msixbundle", ".appx", ".appxbundle", ".msu", ".dll"
    };

    private static readonly HashSet<string> Code = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".js", ".jsx", ".ts", ".tsx", ".py", ".java", ".c", ".cpp", ".cc", ".h", ".hpp",
        ".json", ".xml", ".yml", ".yaml", ".html", ".htm", ".css", ".scss", ".less", ".sql",
        ".ps1", ".psm1", ".bat", ".cmd", ".sh", ".go", ".rs", ".php", ".rb", ".swift", ".kt",
        ".lua", ".vue", ".svelte", ".gradle", ".toml", ".ini", ".config", ".sln", ".csproj"
    };

    public static FileCategory Classify(string extension)
    {
        if (string.IsNullOrEmpty(extension)) return FileCategory.Other;
        if (Images.Contains(extension)) return FileCategory.Images;
        if (Video.Contains(extension)) return FileCategory.Video;
        if (Audio.Contains(extension)) return FileCategory.Audio;
        if (Documents.Contains(extension)) return FileCategory.Documents;
        if (Archives.Contains(extension)) return FileCategory.Archives;
        if (Installers.Contains(extension)) return FileCategory.Installers;
        if (Code.Contains(extension)) return FileCategory.Code;
        return FileCategory.Other;
    }

    public static string Label(FileCategory category) => category switch
    {
        FileCategory.Images => "Images",
        FileCategory.Video => "Video",
        FileCategory.Audio => "Audio",
        FileCategory.Documents => "Documents",
        FileCategory.Archives => "Archives",
        FileCategory.Installers => "Applications & installers",
        FileCategory.Code => "Code & config",
        _ => "Other"
    };

    public static string Accent(FileCategory category) => category switch
    {
        FileCategory.Images => "#F2A65A",
        FileCategory.Video => "#B07CFF",
        FileCategory.Audio => "#4FD1C5",
        FileCategory.Documents => "#6C8CFF",
        FileCategory.Archives => "#F0C36B",
        FileCategory.Installers => "#FF7A9A",
        FileCategory.Code => "#58C7A9",
        _ => "#7C8BA1"
    };

    public static FileCategory[] All { get; } =
    {
        FileCategory.Images, FileCategory.Video, FileCategory.Audio, FileCategory.Documents,
        FileCategory.Archives, FileCategory.Installers, FileCategory.Code, FileCategory.Other
    };
}

public sealed record FileEntry(
    string Path,
    string Directory,
    string Name,
    string Extension,
    long Size,
    DateTime CreatedUtc,
    DateTime ModifiedUtc,
    FileAttributes Attributes)
{
    public bool IsHiddenOrSystem => (Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;
    public FileCategory Category => FileCategories.Classify(Extension);
}

public sealed record DirectoryRow(
    string Path,
    string Parent,
    string Root,
    long TotalSize,
    long FileCount,
    long SubdirCount,
    bool Accessible,
    long ModifiedUnix);

public sealed record DriveSummary(
    string Name,
    string Label,
    string Format,
    DriveType DriveType,
    long TotalBytes,
    long FreeBytes,
    bool IsReady)
{
    public long UsedBytes => Math.Max(0, TotalBytes - FreeBytes);
    public double UsedFraction => TotalBytes <= 0 ? 0 : (double)UsedBytes / TotalBytes;
    public string DisplayName => string.IsNullOrWhiteSpace(Label) ? Name.TrimEnd('\\') : $"{Label} ({Name.TrimEnd('\\')})";
}

public enum ScanPhase
{
    Preparing,
    Enumerating,
    Saving,
    Completed,
    Failed,
    Cancelled
}

public sealed class ScanProgress
{
    public string Root { get; init; } = "";
    public ScanPhase Phase { get; init; }
    public long FilesSeen { get; init; }
    public long DirectoriesSeen { get; init; }
    public long BytesSeen { get; init; }
    public long Errors { get; init; }
    public string CurrentPath { get; init; } = "";
    public TimeSpan Elapsed { get; init; }
    public string? Message { get; init; }
}

public sealed record ScanResult(
    IReadOnlyList<string> Roots,
    long Files,
    long Directories,
    long Bytes,
    long Errors,
    TimeSpan Duration,
    bool Cancelled);

public sealed class DuplicateScanOptions
{
    public IReadOnlyList<string> Roots { get; set; } = Array.Empty<string>();
    public long MinSizeBytes { get; set; } = 1024 * 1024;
    public bool IncludeProtectedPaths { get; set; }
    public int MaxParallelHashing { get; set; } = Math.Max(1, Math.Min(4, Environment.ProcessorCount - 1));
}

public sealed class DuplicateScanProgress
{
    public string Phase { get; init; } = "";
    public long FilesScanned { get; init; }
    public long TotalFiles { get; init; }
    public long FilesHashed { get; init; }
    public long TotalToHash { get; init; }
    public long GroupsFound { get; init; }
    public long ReclaimableBytes { get; init; }
    public string CurrentPath { get; init; } = "";
}

public sealed class DuplicateGroup
{
    public required string Hash { get; init; }
    public required long Size { get; init; }
    public required List<FileEntry> Files { get; init; }
    public long ReclaimableBytes => Size * Math.Max(0, Files.Count - 1);
    public string ShortHash => Hash.Length >= 12 ? Hash[..12] : Hash;
}

public sealed class DuplicateScanResult
{
    public List<DuplicateGroup> Groups { get; } = new();
    public long FilesHashed { get; set; }
    public long Errors { get; set; }
    public TimeSpan Duration { get; set; }
    public long ReclaimableBytes => Groups.Sum(g => g.ReclaimableBytes);
}

public enum ArchiveFormat
{
    Zip,
    Rar,
    Rar5,
    SevenZip,
    Tar,
    GZip,
    BZip2,
    Xz,
    Cab,
    Unknown
}

public sealed class ArchiveSet
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string DirectoryPath { get; init; }
    public required string FirstVolumePath { get; init; }
    public required List<string> Volumes { get; init; }
    public required string Extension { get; init; }
    public ArchiveFormat Format { get; init; }
    public long TotalBytes => Volumes.Sum(v => TryLength(v));
    public bool IsMultiVolume => Volumes.Count > 1;
    public bool NamingContiguous { get; init; } = true;

    private static long TryLength(string path)
    {
        try { return new FileInfo(path).Length; } catch { return 0; }
    }
}

public sealed record ArchiveEntryInfo(string RelativePath, long Size, uint? Crc, bool IsDirectory, bool IsEncrypted);

public sealed class ArchiveListing
{
    public List<ArchiveEntryInfo> Entries { get; } = new();
    public bool ContentEncrypted { get; set; }
    public bool HeaderEncrypted { get; set; }
    public bool ListingComplete { get; set; } = true;
    public bool HasUnsafeEntries { get; set; }
    public bool CrcComparable { get; set; } = true;
    public string Engine { get; set; } = "";
    public string? Error { get; set; }
    public long TotalFiles => Entries.LongCount(e => !e.IsDirectory);
    public long TotalBytes => Entries.Where(e => !e.IsDirectory).Sum(e => e.Size);
}

public enum VerificationLevel
{
    None,
    NamesOnly,
    Sizes,
    Checksums,
    Failed
}

public enum ExtractionStatus
{
    Unknown,
    NotExtracted,
    Extracting,
    Extracted,
    Partial,
    Modified,
    PasswordProtected,
    IncompleteSet,
    Unverifiable,
    Error
}

public sealed class ArchiveInspection
{
    public required ArchiveSet Set { get; init; }
    public ArchiveListing? Listing { get; set; }
    public string? ExtractedFolder { get; set; }
    public ExtractionStatus Status { get; set; } = ExtractionStatus.Unknown;
    public VerificationLevel Level { get; set; }
    public int EntriesTotal { get; set; }
    public int EntriesPresent { get; set; }
    public int EntriesExact { get; set; }
    public long ExtractedBytes { get; set; }
    public string Summary { get; set; } = "";
    public string? Error { get; set; }
    public VerificationResult? Verification { get; set; }
    public DateTime CheckedUtc { get; set; } = DateTime.UtcNow;
    public bool CanRemoveArchive =>
        Status == ExtractionStatus.Extracted &&
        Level is VerificationLevel.Checksums or VerificationLevel.Sizes;
}

public enum RecoveryMode
{
    Manual,
    Confirmation,
    Automatic
}

public enum RecoveryState
{
    Detected,
    Extracting,
    Verifying,
    AwaitingConfirmation,
    Ready,
    Completed,
    Removed,
    Failed,
    Ignored,
    Skipped
}

public sealed class RecoveryRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ArchivePath { get; set; } = "";
    public string ArchiveName { get; set; } = "";
    public string VolumesEncoded { get; set; } = "";
    public string Destination { get; set; } = "";
    public long ArchiveBytes { get; set; }
    public long CreatedUnix { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public long? DecidedUnix { get; set; }
    public string State { get; set; } = RecoveryState.Detected.ToString();
    public string Mode { get; set; } = RecoveryMode.Confirmation.ToString();
    public string Verification { get; set; } = VerificationLevel.None.ToString();
    public long RecoveredBytes { get; set; }
    public string Engine { get; set; } = "";
    public string Message { get; set; } = "";
    public bool UndoAvailable { get; set; }

    public string[] Volumes =>
        string.IsNullOrEmpty(VolumesEncoded) ? Array.Empty<string>() : VolumesEncoded.Split('|', StringSplitOptions.RemoveEmptyEntries);

    public RecoveryState StateValue =>
        Enum.TryParse<RecoveryState>(State, out var s) ? s : RecoveryState.Detected;

    public RecoveryMode ModeValue =>
        Enum.TryParse<RecoveryMode>(Mode, out var m) ? m : RecoveryMode.Confirmation;
}

public sealed record InstalledApp(
    string Name,
    string Version,
    string Publisher,
    string InstallLocation,
    long EstimatedBytes,
    string RegistryHive);
