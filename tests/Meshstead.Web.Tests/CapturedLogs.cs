using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Meshstead.Web.Tests;

/// <summary>
/// Test-only: a logger provider that keeps every formatted message the host logs at Debug or above, every
/// log scope's text, and the full <see cref="Exception.ToString"/> of every logged exception (which includes
/// inner exceptions). The
/// fixture registers it and clears it in <c>ResetAsync</c>, so a test sees only its own logs.
/// </summary>
public sealed class CapturedLogs : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _entries = new();

    /// <summary>Every message and exception text logged since the last <see cref="Clear"/>.</summary>
    public IReadOnlyList<string> Entries => _entries.ToList();

    public void Clear() => _entries.Clear();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose() { }

    private sealed class Logger(CapturedLogs logs, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            logs._entries.Enqueue($"scope {category}: {state}");
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            logs._entries.Enqueue($"{logLevel} {category}: {formatter(state, exception)}");
            if (exception is not null) logs._entries.Enqueue($"{logLevel} {category} exception: {exception}");
        }
    }
}
