using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Ignite.Core.Diagnostics;

/// <summary>
/// Writes log lines to <c>ignite.log</c> in the data directory. The log of the previous run is
/// kept as <c>ignite.previous.log</c>, so a problem can still be reported after a restart
/// (docs/architecture.md#diagnostics).
/// </summary>
public sealed class FileLog : ILoggerFactory
{
    /// <summary>Longest log a run keeps writing; past it, only warnings and errors are written.</summary>
    public const long VerboseLimit = 4 * 1024 * 1024;

    private readonly Lock _lock = new();
    private readonly StreamWriter? _writer;

    public FileLog(string path)
    {
        Path = path;
        try
        {
            if (File.Exists(path))
                File.Move(path, PreviousPath(path), overwrite: true);
            _writer = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Another Ignite holds the file, or the folder is read-only: run without a log.
            _writer = null;
        }
    }

    public string Path { get; }

    public static string PreviousPath(string path) => System.IO.Path.ChangeExtension(path, ".previous.log");

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, ShortName(categoryName));

    public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException("FileLog writes only to its file.");

    /// <summary>The current log, or as much of its end as fits in <paramref name="maxChars"/>.</summary>
    public string ReadTail(int maxChars)
    {
        lock (_lock)
            _writer?.Flush();
        try
        {
            using var reader = new StreamReader(new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            var text = reader.ReadToEnd();
            return text.Length <= maxChars ? text : text[^maxChars..];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    public void Dispose()
    {
        lock (_lock)
            _writer?.Dispose();
    }

    internal static string Format(DateTimeOffset time, LogLevel level, string category, string message, Exception? exception)
    {
        var line = new StringBuilder()
            .Append(time.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
            .Append(' ')
            .Append(LevelName(level))
            .Append(' ')
            .Append(category)
            .Append(": ")
            .Append(message);
        if (exception is not null)
            line.Append(Environment.NewLine).Append(exception);
        return line.ToString();
    }

    private void Write(LogLevel level, string category, string message, Exception? exception)
    {
        if (_writer is null)
            return;
        var line = Format(DateTimeOffset.Now, level, category, message, exception);
        lock (_lock)
        {
            if (_writer.BaseStream.Length > VerboseLimit && level < LogLevel.Warning)
                return;
            _writer.WriteLine(line);
            _writer.Flush();
        }
    }

    private static string ShortName(string category) => category[(category.LastIndexOf('.') + 1)..];

    private static string LevelName(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRC",
        LogLevel.Debug => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        LogLevel.Critical => "CRT",
        _ => "---",
    };

    private sealed class FileLogger(FileLog log, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                log.Write(logLevel, category, formatter(state, exception), exception);
        }
    }
}
