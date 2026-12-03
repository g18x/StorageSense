using Microsoft.Win32;

namespace StorageSense.Core;

public sealed class ToolPaths
{
    public string? WinRar { get; set; }
    public string? UnRar { get; set; }
    public string? Rar { get; set; }
    public string? SevenZip { get; set; }
    public string? WinRarVersion { get; set; }
    public string? UnRarVersion { get; set; }
    public bool WinRarInstalled => !string.IsNullOrEmpty(WinRar) || !string.IsNullOrEmpty(UnRar);
    public bool SevenZipInstalled => !string.IsNullOrEmpty(SevenZip);

    public string StatusText => WinRarInstalled
        ? $"WinRAR {WinRarVersion ?? ""} detected"
        : "WinRAR not detected — ZIP and 7Z verification still available";
}

public static class ToolLocator
{
    public static ToolPaths Detect(string? overrideWinRar = null)
    {
        var result = new ToolPaths();
        var winrarDirs = new List<string>();

        if (!string.IsNullOrWhiteSpace(overrideWinRar))
        {
            var trimmed = overrideWinRar!.Trim('"');
            if (File.Exists(trimmed))
            {
                result.WinRar = trimmed;
                winrarDirs.Add(Path.GetDirectoryName(trimmed)!);
            }
        }

        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            TryReadRegistry(view, @"SOFTWARE\WinRAR", "exe64", path =>
            {
                if (File.Exists(path))
                {
                    result.WinRar = path;
                    winrarDirs.Add(Path.GetDirectoryName(path)!);
                }
            });
            TryReadRegistry(view, @"SOFTWARE\WinRAR", "exe32", path =>
            {
                if (File.Exists(path))
                {
                    result.WinRar ??= path;
                    winrarDirs.Add(Path.GetDirectoryName(path)!);
                }
            });
            TryReadRegistry(view, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\WinRAR.exe", "", path =>
            {
                var clean = path.Trim('"');
                if (File.Exists(clean))
                {
                    result.WinRar ??= clean;
                    winrarDirs.Add(Path.GetDirectoryName(clean)!);
                }
            }, defaultValueName: true);
            TryReadRegistry(view, @"SOFTWARE\7-Zip", "Path", dir =>
            {
                var exe = Path.Combine(dir, "7z.exe");
                if (File.Exists(exe)) result.SevenZip ??= exe;
            });
        }

        winrarDirs.Add(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WinRAR"));
        winrarDirs.Add(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "WinRAR"));

        foreach (var dir in winrarDirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(dir)) continue;
            var winrar = Path.Combine(dir, "WinRAR.exe");
            var unrar = Path.Combine(dir, "UnRAR.exe");
            var rar = Path.Combine(dir, "Rar.exe");
            if (result.WinRar is null && File.Exists(winrar)) result.WinRar = winrar;
            if (result.UnRar is null && File.Exists(unrar)) result.UnRar = unrar;
            if (result.Rar is null && File.Exists(rar)) result.Rar = rar;
        }

        if (result.UnRar is null && result.WinRar is not null)
        {
            var companion = Path.Combine(Path.GetDirectoryName(result.WinRar)!, "UnRAR.exe");
            if (File.Exists(companion)) result.UnRar = companion;
        }

        if (result.SevenZip is null)
        {
            foreach (var candidate in new[]
                     {
                         @"C:\Program Files\7-Zip\7z.exe",
                         @"C:\Program Files (x86)\7-Zip\7z.exe"
                     })
            {
                if (File.Exists(candidate))
                {
                    result.SevenZip = candidate;
                    break;
                }
            }
        }

        try
        {
            if (result.WinRar is not null)
                result.WinRarVersion = System.Diagnostics.FileVersionInfo.GetVersionInfo(result.WinRar).ProductVersion;
            if (result.UnRar is not null)
                result.UnRarVersion = System.Diagnostics.FileVersionInfo.GetVersionInfo(result.UnRar).ProductVersion;
        }
        catch
        {
            // Version metadata is cosmetic only.
        }

        return result;
    }

    private static void TryReadRegistry(
        RegistryView view,
        string keyPath,
        string valueName,
        Action<string> onValue,
        bool defaultValueName = false)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var key = baseKey.OpenSubKey(keyPath);
            if (key is null) return;
            var raw = key.GetValue(defaultValueName ? null! : valueName)?.ToString();
            if (!string.IsNullOrWhiteSpace(raw)) onValue(raw);
        }
        catch
        {
            // Registry access is best-effort.
        }
    }
}
