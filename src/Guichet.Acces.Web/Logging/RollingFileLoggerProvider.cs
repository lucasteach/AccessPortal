using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace Guichet.Acces.Web.Logging;

public sealed class FileLoggingOptions
{
    public bool FileEnabled { get; set; } = true;

    public string FilePath { get; set; } = "App_Data/logs";

    public int RetainedDays { get; set; } = 30;

    public LogLevel MinLevel { get; set; } = LogLevel.Information;

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        if (FileEnabled && string.IsNullOrWhiteSpace(FilePath))
        {
            errors.Add("Guichet:Logging:FilePath est requis lorsque Guichet:Logging:FileEnabled vaut true.");
        }

        if (RetainedDays is < 1 or > 3650)
        {
            errors.Add("Guichet:Logging:RetainedDays doit être compris entre 1 et 3650.");
        }

        return errors;
    }
}

public sealed class RollingFileLoggerProvider : ILoggerProvider
{
    private readonly string _directory;
    private readonly int _retainedDays;
    private readonly LogLevel _minLevel;
    private readonly TimeProvider _clock;
    private readonly Lock _writeLock = new();
    private readonly ConcurrentDictionary<string, RollingFileLogger> _loggers = new(StringComparer.Ordinal);
    private DateOnly _lastCleanupDate;
    private bool _disposed;

    public RollingFileLoggerProvider(
        string directory,
        int retainedDays,
        LogLevel minLevel = LogLevel.Information,
        TimeProvider? clock = null)
    {
        _directory = Path.GetFullPath(directory);
        _retainedDays = Math.Max(1, retainedDays);
        _minLevel = minLevel;
        _clock = clock ?? TimeProvider.System;
    }

    public ILogger CreateLogger(string categoryName) =>
        _loggers.GetOrAdd(categoryName, name => new RollingFileLogger(this, name));

    public void Dispose()
    {
        _disposed = true;
        _loggers.Clear();
    }

    internal bool IsEnabled(LogLevel logLevel) =>
        !_disposed && logLevel != LogLevel.None && logLevel >= _minLevel;

    internal void Write(
        string category,
        LogLevel logLevel,
        EventId eventId,
        string message,
        Exception? exception)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        var now = _clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var line = FormatEntry(now, logLevel, category, eventId, message, exception);

        lock (_writeLock)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(_directory);
                var filePath = Path.Combine(_directory, $"guichet-{today:yyyyMMdd}.log");
                File.AppendAllText(filePath, line, Encoding.UTF8);

                if (_lastCleanupDate != today)
                {
                    CleanupOldLogs(today);
                    _lastCleanupDate = today;
                }
            }
            catch
            {
                // Ne jamais faire planter le processus applicatif sur une erreur d'écriture de journal.
            }
        }
    }

    private void CleanupOldLogs(DateOnly today)
    {
        var cutoff = today.AddDays(-_retainedDays);

        foreach (var file in Directory.EnumerateFiles(_directory, "guichet-*.log"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (name.Length != "guichet-yyyyMMdd".Length)
            {
                continue;
            }

            var dateSegment = name["guichet-".Length..];
            if (!DateOnly.TryParseExact(
                    dateSegment,
                    "yyyyMMdd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var fileDate))
            {
                continue;
            }

            if (fileDate < cutoff)
            {
                try
                {
                    File.Delete(file);
                }
                catch
                {
                }
            }
        }
    }

    private static string FormatEntry(
        DateTimeOffset timestamp,
        LogLevel logLevel,
        string category,
        EventId eventId,
        string message,
        Exception? exception)
    {
        var level = logLevel switch
        {
            LogLevel.Trace => "TRC",
            LogLevel.Debug => "DBG",
            LogLevel.Information => "INF",
            LogLevel.Warning => "WRN",
            LogLevel.Error => "ERR",
            LogLevel.Critical => "CRT",
            _ => "INF"
        };

        var sb = new StringBuilder();
        sb.Append(timestamp.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
        sb.Append(" [").Append(level).Append("] ");
        sb.Append(category);
        if (eventId.Id != 0)
        {
            sb.Append('(').Append(eventId.Id).Append(')');
        }

        sb.Append(" : ").AppendLine(message);
        if (exception is not null)
        {
            sb.AppendLine(exception.ToString());
        }

        return sb.ToString();
    }

    private sealed class RollingFileLogger(
        RollingFileLoggerProvider provider,
        string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => provider.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var message = formatter(state, exception);
            if (string.IsNullOrEmpty(message) && exception is null)
            {
                return;
            }

            provider.Write(category, logLevel, eventId, message, exception);
        }
    }
}
