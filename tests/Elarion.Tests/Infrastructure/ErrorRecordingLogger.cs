using Microsoft.Extensions.Logging;

namespace Elarion.Tests.Infrastructure;

/// <summary>A logger that keeps the errors written to it, with their exceptions, and drops everything else.</summary>
internal sealed class ErrorRecordingLogger : ILogger {
    public List<(string Message, Exception? Exception)> Errors { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull {
        return null;
    }

    public bool IsEnabled(LogLevel logLevel) {
        return true;
    }

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) {
        if (logLevel == LogLevel.Error)
            Errors.Add((formatter(state, exception), exception));
    }
}
