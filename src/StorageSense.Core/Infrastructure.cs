using System.Text.RegularExpressions;

namespace StorageSense.Core;

public static class AppPaths
{
    public static string DataRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StorageSense");

    public static string IndexPath => Path.Combine(DataRoot, "index.db");
    public static string SettingsPath => Path.Combine(DataRoot, "settings.json");
    public static string SecurityPath => Path.Combine(DataRoot, "security.json");
    public static string LogsDirectory => Path.Combine(DataRoot, "logs");
    public static string CrashDirectory => Path.Combine(DataRoot, "crash");

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(DataRoot);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(CrashDirectory);
    }
}

public static class PathPolicy
{
    private static readonly string WindowsDir =
        Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');

    private static readonly string[] HardProtectedRoots = BuildHardProtectedRoots();

    private static readonly string[] AutoProtectedSegments =
    {
        @"\appdata\", @"\.git\", @"\.ssh\", @"\.gnupg\", @"\node_modules\", @"\windows\",
        @"\program files\", @"\program files (x86)\", @"\programdata\", @"\$recycle.bin\",
        @"\system volume information\", @"\recovery\", @"\perflogs\"
    };

    private static readonly HashSet<string> SkipDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "$Recycle.Bin", "System Volume Information", "$WinREAgent", "Config.Msi", "Recovery",
        "PerfLogs", "Windows.old", "$Windows.~BT", "$Windows.~WS", "$SysReset"
    };

    private static readonly HashSet<string> SkipFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "pagefile.sys", "hiberfil.sys", "swapfile.sys", "dumpstack.log.tmp", "bootmgr",
        "bootnxt", "BOOTSECT.BAK"
    };

    private static string[] BuildHardProtectedRoots()
    {
        var roots = new List<string>
        {
            WindowsDir,
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd('\\'),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).TrimEnd('\\'),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData).TrimEnd('\\'),
            @"C:\System Volume Information",
            @"C:\Recovery",
            @"C:\PerfLogs",
            AppPaths.DataRoot
        };
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType == DriveType.Fixed && drive.IsReady)
            {
                roots.Add(Path.Combine(drive.RootDirectory.FullName, "$Recycle.Bin"));
            }
        }
        return roots.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try
        {
            var full = Path.GetFullPath(path);
            if (full.Length > 3) full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return full;
        }
        catch
        {
            return path.TrimEnd('\\');
        }
    }

    public static bool IsUnder(string candidate, string root)
    {
        if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(root)) return false;
        var c = Normalize(candidate);
        var r = Normalize(root);
        if (string.Equals(c, r, StringComparison.OrdinalIgnoreCase)) return true;
        return c.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsHardProtected(string path)
    {
        var p = Normalize(path);
        if (p.Length == 0) return true;
        foreach (var root in HardProtectedRoots)
        {
            if (IsUnder(p, root)) return true;
        }
        var name = Path.GetFileName(p);
        if (SkipFileNames.Contains(name)) return true;
        return false;
    }

    public static bool IsAutoProtected(string path)
    {
        if (IsHardProtected(path)) return true;

        // Temporary files are disposable by definition. Without this exception every
        // path under %LOCALAPPDATA% would be untouchable, including the temp folder.
        var normalized = Normalize(path);
        var tempRoot = Normalize(Path.GetTempPath());
        if (tempRoot.Length > 0 && IsUnder(normalized, tempRoot)) return false;

        var decorated = @"\" + normalized.TrimStart('\\') + @"\";
        return AutoProtectedSegments.Any(seg => decorated.Contains(seg, StringComparison.OrdinalIgnoreCase));
    }

    public static bool ShouldSkipDirectory(string path)
    {
        var name = Path.GetFileName(Normalize(path));
        if (SkipDirectoryNames.Contains(name)) return true;
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.System) != 0 && (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsArchivePathAllowed(string path)
    {
        return !SkipFileNames.Contains(Path.GetFileName(path)) && !IsHardProtected(path);
    }

    public static bool IsValidDeleteTarget(string path)
    {
        var p = Normalize(path);
        if (p.Length < 4) return false;
        if (!File.Exists(p)) return false;
        if (IsHardProtected(p)) return false;
        try
        {
            var attrs = File.GetAttributes(p);
            if ((attrs & FileAttributes.ReparsePoint) != 0) return false;
        }
        catch
        {
            return false;
        }
        return true;
    }

    public static IEnumerable<string> DriveRoots(bool readyOnly = true)
    {
        foreach (var d in DriveInfo.GetDrives())
        {
            if (readyOnly && !d.IsReady) continue;
            if (d.DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Network)
            {
                yield return d.RootDirectory.FullName;
            }
        }
    }

    public static string CleanRelative(string relative)
    {
        var value = relative.Replace('\\', '/').Trim();
        value = value.TrimStart('/');
        var cleaned = Regex.Replace(value, @"(^|/)\.\.(/|$)", "$1$2");
        return cleaned.Replace('/', Path.DirectorySeparatorChar);
    }
}
