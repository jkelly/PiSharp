// Decision 0019 (docs/desktop-host-api.md, section 1): the host has no window, so it logs to logs\host-YYYYMMDD.log (local date), one line per
// entry: time, level, category, message and the exception. Writes are serialized; a log file that can't be written is skipped, never fatal.
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace PiSharp.Desktop.Host;

/// <summary>Logs to <c>logs\host-YYYYMMDD.log</c>.</summary>
internal sealed class FileLogProvider(string directory) : ILoggerProvider
{
    private readonly Lock gate = new();

    /// <summary>The file of <paramref name="day"/>.</summary>
    public static string PathFor(string directory, DateTime day) =>
        Path.Join(directory, "host-" + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log");

    /// <inheritdoc/>
    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    /// <summary>Appends one line.</summary>
    public void Write(string line)
    {
        var now = DateTime.Now;
        lock (gate)
        {
            try
            {
                Directory.CreateDirectory(directory);
                File.AppendAllText(PathFor(directory, now), now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + line + Environment.NewLine);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Logging never stops the host.
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose() { }

    private sealed class FileLogger(FileLogProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var text = formatter(state, exception);
            owner.Write($"[{Short(logLevel)}] {category}: {text}" + (exception is null ? "" : Environment.NewLine + exception));
        }

        private static string Short(LogLevel level) => level switch
        {
            LogLevel.Trace => "trce",
            LogLevel.Debug => "dbug",
            LogLevel.Information => "info",
            LogLevel.Warning => "warn",
            LogLevel.Error => "fail",
            _ => "crit",
        };
    }
}
