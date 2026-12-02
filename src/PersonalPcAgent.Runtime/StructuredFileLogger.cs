using System.Text.Json;
using PersonalPcAgent.Core.Interfaces;
using PersonalPcAgent.Security;

namespace PersonalPcAgent.Runtime;

public sealed record LogEntry(
    DateTimeOffset TimestampUtc,
    string Level,
    string Category,
    string Message,
    IReadOnlyDictionary<string, object?> Properties);

/// <summary>
/// Thread-safe JSONL file logger that redacts secrets before writing to disk or memory ring buffer.
/// </summary>
public sealed class StructuredFileLogger : IStructuredLogger
{
    private readonly string _logsDirectory;
    private readonly object _sync = new();
    private readonly Queue<LogEntry> _recentEntries = new();
    private const int MaxRecentEntries = 200;

    public event EventHandler<LogEntry>? EntryLogged;

    public StructuredFileLogger(string logsDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logsDirectory);
        _logsDirectory = logsDirectory;
    }

    public void Info(string category, string message, IReadOnlyDictionary<string, object?>? properties = null) =>
        Write("INFO", category, message, null, properties);

    public void Warn(string category, string message, IReadOnlyDictionary<string, object?>? properties = null) =>
        Write("WARN", category, message, null, properties);

    public void Error(string category, string message, Exception? exception = null, IReadOnlyDictionary<string, object?>? properties = null) =>
        Write("ERROR", category, message, exception, properties);

    public IReadOnlyList<LogEntry> GetRecentEntries()
    {
        lock (_sync)
        {
            return _recentEntries.ToList();
        }
    }

    private void Write(
        string level,
        string category,
        string message,
        Exception? exception,
        IReadOnlyDictionary<string, object?>? properties)
    {
        var safeMessage = SensitiveDataRedactor.Redact(message);
        var props = SensitiveDataRedactor.RedactDictionary(properties);
        if (exception is not null)
        {
            var mutable = new Dictionary<string, object?>(props, StringComparer.OrdinalIgnoreCase)
            {
                ["exceptionType"] = exception.GetType().FullName,
                ["exceptionMessage"] = SensitiveDataRedactor.Redact(exception.Message)
            };
            props = mutable;
        }

        var entry = new LogEntry(DateTimeOffset.UtcNow, level, category, safeMessage, props);
        var line = JsonSerializer.Serialize(entry);

        lock (_sync)
        {
            _recentEntries.Enqueue(entry);
            while (_recentEntries.Count > MaxRecentEntries)
            {
                _recentEntries.Dequeue();
            }

            try
            {
                Directory.CreateDirectory(_logsDirectory);
                var filePath = Path.Combine(_logsDirectory, $"agent-{DateTimeOffset.UtcNow:yyyyMMdd}.jsonl");
                File.AppendAllText(filePath, line + Environment.NewLine);
            }
            catch
            {
                // Logging must never crash the runtime if disk is temporarily unavailable.
            }
        }

        EntryLogged?.Invoke(this, entry);
    }
}
