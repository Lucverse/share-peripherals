using System.Collections.Concurrent;

namespace FlowDesk.Core.Logging;

public enum LogLevel
{
    Debug,
    Info,
    Warn,
    Error
}

public sealed record LogEntry(
    DateTimeOffset Timestamp,
    LogLevel Level,
    string Category,
    string Message)
{
    public string FormattedConsoleLine =>
        $"[{Timestamp:HH:mm:ss.fff}] [{Level.ToString().ToUpperInvariant(),-5}] [{Category,-5}] {Message}";

    public string FormattedFileLine =>
        $"[{Timestamp:yyyy-MM-dd HH:mm:ss.fff}] [{Level.ToString().ToUpperInvariant(),-5}] [{Category,-5}] {Message}";
}

/// <summary>
/// Thread-safe application logger with millisecond timestamps, category tags,
/// in-memory history for the UI console drawer, and optional daily file persistence.
/// </summary>
public sealed class FlowDeskLogger : IDisposable
{
    private readonly ConcurrentQueue<LogEntry> _history = new();
    private readonly Lock _fileLock = new();
    private readonly int _maxHistory;
    private StreamWriter? _fileWriter;

    public event Action<LogEntry>? EntryLogged;

    public FlowDeskLogger(int maxHistory = 500)
    {
        _maxHistory = maxHistory;
    }

    public void EnableFileLogging(string logsDirectory)
    {
        try
        {
            Directory.CreateDirectory(logsDirectory);
            string filePath = Path.Combine(logsDirectory, $"flowdesk-{DateTime.Now:yyyyMMdd}.log");
            lock (_fileLock)
            {
                _fileWriter?.Dispose();
                var fs = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                _fileWriter = new StreamWriter(fs) { AutoFlush = true };
            }
            Info("APP", $"Log file initialized: {filePath}");
        }
        catch (Exception ex)
        {
            Warn("APP", $"Could not open log file: {ex.Message}");
        }
    }

    public IReadOnlyList<LogEntry> GetHistory() => _history.ToArray();

    public void Log(LogLevel level, string category, string message)
    {
        var entry = new LogEntry(DateTimeOffset.Now, level, category, message);
        _history.Enqueue(entry);
        while (_history.Count > _maxHistory && _history.TryDequeue(out _)) { }

        lock (_fileLock)
        {
            try
            {
                _fileWriter?.WriteLine(entry.FormattedFileLine);
            }
            catch
            {
                // Never throw from logging
            }
        }

        EntryLogged?.Invoke(entry);
    }

    public void Debug(string category, string message) => Log(LogLevel.Debug, category, message);
    public void Info(string category, string message) => Log(LogLevel.Info, category, message);
    public void Warn(string category, string message) => Log(LogLevel.Warn, category, message);
    public void Error(string category, string message) => Log(LogLevel.Error, category, message);

    public void Dispose()
    {
        lock (_fileLock)
        {
            _fileWriter?.Dispose();
            _fileWriter = null;
        }
    }
}
