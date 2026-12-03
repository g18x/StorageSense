using Microsoft.Win32;

namespace StorageSense.Core;

public sealed class InstalledAppsService
{
    private readonly Dictionary<string, long> _sizeCache = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _cacheStamp = DateTime.MinValue;

    public Task<IReadOnlyList<InstalledApp>> GetAppsAsync(bool computeSizes, CancellationToken ct)
    {
        return Task.Run(() => GetApps(computeSizes, ct), ct);
    }

    public IReadOnlyList<InstalledApp> GetApps(bool computeSizes, CancellationToken ct)
    {
        var apps = new List<InstalledApp>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        ReadHive(RegistryHive.LocalMachine, RegistryView.Registry64, apps, seen, ct);
        ReadHive(RegistryHive.LocalMachine, RegistryView.Registry32, apps, seen, ct);
        ReadHive(RegistryHive.CurrentUser, RegistryView.Registry64, apps, seen, ct);
        ReadHive(RegistryHive.CurrentUser, RegistryView.Registry32, apps, seen, ct);

        ct.ThrowIfCancellationRequested();
        if (computeSizes)
        {
            if ((DateTime.UtcNow - _cacheStamp).TotalMinutes > 10) _sizeCache.Clear();
            foreach (var app in apps)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(app.InstallLocation)) continue;
                var size = EstimateSize(app.InstallLocation, ct);
                if (size > 0)
                {
                    _sizeCache[app.InstallLocation] = size;
                    var index = apps.IndexOf(app);
                    if (index >= 0) apps[index] = app with { EstimatedBytes = size };
                }
            }
            _cacheStamp = DateTime.UtcNow;
        }

        return apps
            .OrderByDescending(a => a.EstimatedBytes)
            .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static void ReadHive(
        RegistryHive hive,
        RegistryView view,
        List<InstalledApp> apps,
        HashSet<string> seen,
        CancellationToken ct)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var uninstall = baseKey.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            if (uninstall is null) return;

            foreach (var subName in uninstall.GetSubKeyNames())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var sub = uninstall.OpenSubKey(subName);
                    if (sub is null) continue;
                    var name = sub.GetValue("DisplayName")?.ToString()?.Trim();
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (sub.GetValue("SystemComponent") is int sc && sc == 1) continue;
                    if (string.Equals(sub.GetValue("ReleaseType")?.ToString(), "Update", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var displayVersion = sub.GetValue("DisplayVersion")?.ToString() ?? "";
                    var publisher = sub.GetValue("Publisher")?.ToString() ?? "";
                    var location = sub.GetValue("InstallLocation")?.ToString() ?? "";
                    location = location.Trim().Trim('"');
                    if (location.Length == 0)
                    {
                        var uninstallString = sub.GetValue("UninstallString")?.ToString() ?? "";
                        location = GuessFromUninstallString(uninstallString);
                    }
                    if (location.Length > 0)
                    {
                        try { location = PathPolicy.Normalize(location); } catch { }
                        if (!Directory.Exists(location)) location = "";
                    }

                    var key = name + "|" + displayVersion + "|" + location;
                    if (!seen.Add(key)) continue;

                    apps.Add(new InstalledApp(
                        name,
                        displayVersion,
                        publisher,
                        location,
                        0,
                        hive == RegistryHive.LocalMachine ? "Machine" : "User"));
                }
                catch
                {
                    // Individual registry keys can be malformed; skip them.
                }
            }
        }
        catch
        {
            // A hive can be unreadable under policy; other hives still load.
        }
    }

    private static string GuessFromUninstallString(string uninstallString)
    {
        if (string.IsNullOrWhiteSpace(uninstallString)) return "";
        var value = uninstallString.Trim();
        string? exe = null;
        if (value.StartsWith('"'))
        {
            var end = value.IndexOf('"', 1);
            if (end > 1) exe = value[1..end];
        }
        else
        {
            var space = value.IndexOf(' ');
            exe = space > 0 ? value[..space] : value;
        }
        if (string.IsNullOrWhiteSpace(exe)) return "";
        try
        {
            if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return "";
            var dir = Path.GetDirectoryName(exe);
            return string.IsNullOrWhiteSpace(dir) ? "" : dir!;
        }
        catch
        {
            return "";
        }
    }

    public long EstimateSize(string folder, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return 0;
        if (_sizeCache.TryGetValue(folder, out var cached) && (DateTime.UtcNow - _cacheStamp).TotalMinutes < 10)
            return cached;

        long total = 0;
        var stack = new Stack<string>();
        stack.Push(folder);
        var visited = 0;
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var current = stack.Pop();
            try
            {
                var info = new DirectoryInfo(current);
                foreach (var file in info.EnumerateFiles())
                {
                    if (++visited > 200_000) return total;
                    try { total += file.Length; } catch { }
                }
                foreach (var child in info.EnumerateDirectories())
                {
                    try
                    {
                        if ((child.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    }
                    catch { continue; }
                    if (PathPolicy.ShouldSkipDirectory(child.FullName)) continue;
                    stack.Push(child.FullName);
                }
            }
            catch { }
        }
        _sizeCache[folder] = total;
        return total;
    }
}
