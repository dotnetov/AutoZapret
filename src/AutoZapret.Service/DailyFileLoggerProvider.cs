using AutoZapret.Infrastructure;
using Microsoft.Extensions.Logging;

namespace AutoZapret.Service;

public sealed class DailyFileLoggerProvider : ILoggerProvider
{
    private readonly AppPaths _paths;
    private readonly object _sync = new();

    public DailyFileLoggerProvider(AppPaths paths)
    {
        _paths = paths;
        _paths.EnsureCreated();
        foreach (var file in Directory.EnumerateFiles(_paths.LogsRoot, "service-*.log"))
        {
            try { if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-14)) File.Delete(file); }
            catch { }
        }
    }

    public ILogger CreateLogger(string categoryName) => new DailyFileLogger(this, categoryName);
    public void Dispose() { }

    private void Write(LogLevel level, string category, string message, Exception? exception)
    {
        var line = $"{DateTimeOffset.Now:O} [{level}] {category}: {message}";
        if (exception is not null) line += Environment.NewLine + exception;
        lock (_sync)
        {
            try { File.AppendAllText(Path.Combine(_paths.LogsRoot, $"service-{DateTime.UtcNow:yyyyMMdd}.log"), line + Environment.NewLine); }
            catch { }
        }
    }

    private sealed class DailyFileLogger(DailyFileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) provider.Write(logLevel, category, formatter(state, exception), exception);
        }
    }
}
