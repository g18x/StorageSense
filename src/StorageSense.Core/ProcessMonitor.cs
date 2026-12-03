using System.Diagnostics;
using System.Management;
using System.Text;

namespace StorageSense.Core;

public sealed record ExtractorActivity(
    int ProcessId,
    string ProcessName,
    string CommandLine,
    string? ArchivePath,
    string? DestinationPath,
    bool IsExtraction);

public sealed class ExtractionProcessMonitor
{
    private static readonly string[] TargetNames =
    {
        "WinRAR.exe", "UnRAR.exe", "Rar.exe", "7z.exe", "7zG.exe", "7zFM.exe",
        "PeaZip.exe", "Bandizip.exe", "WinZip32.exe", "WinZip64.exe"
    };

    public IReadOnlyList<ExtractorActivity> GetActivities()
    {
        var results = new List<ExtractorActivity>();
        try
        {
            var filter = string.Join(" OR ", TargetNames.Select(n => $"Name='{n}'"));
            using var searcher = new ManagementObjectSearcher(
                "SELECT ProcessId, Name, CommandLine FROM Win32_Process WHERE " + filter);
            using var collection = searcher.Get();
            foreach (ManagementObject process in collection)
            {
                try
                {
                    var pid = Convert.ToInt32(process["ProcessId"] ?? 0);
                    var name = process["Name"]?.ToString() ?? "unknown";
                    var commandLine = process["CommandLine"]?.ToString() ?? "";
                    var parsed = ParseCommandLine(pid, name, commandLine);
                    if (parsed is not null) results.Add(parsed);
                }
                catch
                {
                    // Per-process access can be denied; ignore that process.
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            // WMI can be unavailable on hardened systems. Presence-only fallback follows.
            AppLogger.Instance.Warn("Extractor process query failed.", ex.Message);
            results.AddRange(PresenceOnlyFallback());
        }
        return results;
    }

    private static IEnumerable<ExtractorActivity> PresenceOnlyFallback()
    {
        foreach (var name in TargetNames)
        {
            var bare = Path.GetFileNameWithoutExtension(name);
            Process[] processes;
            try { processes = Process.GetProcessesByName(bare); }
            catch { continue; }
            foreach (var process in processes)
            {
                using (process)
                {
                    yield return new ExtractorActivity(process.Id, name, "", null, null, false);
                }
            }
        }
    }

    public static ExtractorActivity? ParseCommandLine(int pid, string processName, string commandLine)
    {
        var tokens = Tokenize(commandLine);
        if (tokens.Count == 0)
        {
            return new ExtractorActivity(pid, processName, commandLine, null, null, false);
        }

        string? archive = null;
        var archiveIndex = -1;
        for (var i = 1; i < tokens.Count; i++)
        {
            var candidate = tokens[i].Trim('"');
            if (string.IsNullOrWhiteSpace(candidate) || candidate.StartsWith('-')) continue;
            try
            {
                if (File.Exists(candidate) && ArchiveNames.IsArchiveLikeName(candidate))
                {
                    archive = PathPolicy.Normalize(candidate);
                    archiveIndex = i;
                    break;
                }
            }
            catch { }
        }

        var lowerName = processName.ToLowerInvariant();
        var isExtractionTool = lowerName.Contains("unrar") || lowerName.Contains("7z") ||
                               lowerName.Contains("peazip") || lowerName.Contains("bandizip") ||
                               lowerName.Contains("winzip");
        var commandToken = tokens.Skip(1)
            .FirstOrDefault(t => !t.StartsWith('-') && !t.StartsWith('/') &&
                                 !string.Equals(t.Trim('"'), archive, StringComparison.OrdinalIgnoreCase))
            ?.Trim('"').ToLowerInvariant();
        var isExtraction = commandToken is "x" or "e" ||
                           (isExtractionTool && tokens.Any(t => t.Trim('"').Equals("x", StringComparison.OrdinalIgnoreCase) ||
                                                                 t.Trim('"').Equals("e", StringComparison.OrdinalIgnoreCase)));

        if (lowerName.Contains("winrar") && commandToken is not ("x" or "e"))
        {
            isExtraction = false;
        }

        string? destination = null;
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i].Trim('"');
            if (token.StartsWith("-o", StringComparison.OrdinalIgnoreCase) && token.Length > 2)
            {
                var value = token[2..].Trim('"');
                if (!string.IsNullOrWhiteSpace(value) && value != "+" && value != "-")
                {
                    destination = LooksLikePath(value) ? PathPolicy.Normalize(value) : destination;
                }
            }
        }

        if (destination is null && archiveIndex >= 0)
        {
            for (var i = archiveIndex + 1; i < tokens.Count; i++)
            {
                var token = tokens[i].Trim('"');
                if (string.IsNullOrWhiteSpace(token) || token.StartsWith('-')) continue;
                if (LooksLikePath(token))
                {
                    try
                    {
                        var parent = Path.GetDirectoryName(token);
                        if (Directory.Exists(token) || (!string.IsNullOrEmpty(parent) && Directory.Exists(parent)))
                        {
                            destination = PathPolicy.Normalize(token);
                            break;
                        }
                    }
                    catch { }
                }
            }
        }

        return new ExtractorActivity(pid, processName, commandLine, archive, destination, isExtraction);
    }

    private static bool LooksLikePath(string value)
    {
        return value.Contains('\\') || value.Contains('/') ||
               (value.Length > 2 && value[1] == ':');
    }

    public static List<string> Tokenize(string commandLine)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        foreach (var ch in commandLine)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                current.Append(ch);
                continue;
            }
            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }
            current.Append(ch);
        }
        if (current.Length > 0) tokens.Add(current.ToString());
        return tokens;
    }
}
