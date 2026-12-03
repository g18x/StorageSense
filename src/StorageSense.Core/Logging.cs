using System.Collections.Concurrent;
using System.Text;

namespace StorageSense.Core;

public sealed record LogEntry(DateTime TimestampLocal, string Level, string Message, string? Detail);

public sealed class AppLogger
{
    private static readonly Lazy<AppLogger> LazyInstance = new(() => new AppLogger());
    public static AppLogger Instance => LazyInstance.Value;

    private readonly object _gate = new();
    private readonly ConcurrentQueue<LogEntry> _recent = new();
    private readonly string _filePath;
    private long _fileSize;

    public event Action<LogEntry>? EntryWritten;

    private AppLogger()
    {
        AppPaths.EnsureCreated();
        _filePath = Path.Combine(AppPaths.LogsDirectory, $"storage-sense-{DateTime.Now:yyyy-MM-dd}.log");
        try
        {
            if (File.Exists(_filePath)) _fileSize = new FileInfo(_filePath).Length;
        }
        catch
        {
            _fileSize = 0;
        }
    }

    public void Info(string message, string? detail = null) => Write("INFO", message, detail);
    public void Warn(string message, string? detail = null) => Write("WARN", message, detail);
    public void Error(string message, string? detail = null) => Write("ERROR", message, detail);

    public void Write(string level, string message, string? detail = null)
    {
        var entry = new LogEntry(DateTime.Now, level, message, detail);
        _recent.Enqueue(entry);
        while (_recent.Count > 1000 && _recent.TryDequeue(out _)) { }

        try
        {
            var line = new StringBuilder()
                .Append(entry.TimestampLocal.ToString("yyyy-MM-dd HH:mm:ss.fff"))
                .Append(" [").Append(level).Append("] ")
                .Append(message);
            if (!string.IsNullOrWhiteSpace(detail)) line.Append(" | ").Append(detail);
            line.AppendLine();

            lock (_gate)
            {
                if (_fileSize > 8 * 1024 * 1024)
                {
                    var archived = Path.Combine(
                        AppPaths.LogsDirectory,
                        $"storage-sense-{DateTime.Now:yyyy-MM-dd-HHmmss}.log");
                    File.Move(_filePath, archived, overwrite: true);
                    _fileSize = 0;
                }
                File.AppendAllText(_filePath, line.ToString(), Encoding.UTF8);
                _fileSize += line.Length;
            }
        }
        catch
        {
            // Logging must never take the app down.
        }

        try { EntryWritten?.Invoke(entry); } catch { }
    }

    public IReadOnlyList<LogEntry> Recent(int count = 300) =>
        _recent.Reverse().Take(count).ToList();

    public string LogFilePath => _filePath;

    public IReadOnlyList<string> TailFile(int maxLines = 500)
    {
        try
        {
            if (!File.Exists(_filePath)) return Array.Empty<string>();
            return File.ReadLines(_filePath).TakeLast(maxLines).ToList();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }
}
