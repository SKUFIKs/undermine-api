using Microsoft.Extensions.Logging;

namespace UnderMineApi.Tests;

internal sealed class CapturingLogger<T> : ILogger<T>
{
    private readonly List<string> _entries = new();

    public IReadOnlyList<string> Entries
    {
        get
        {
            lock (_entries)
                return _entries.ToList();
        }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var line = formatter(state, exception);
        if (exception != null)
            line += " | " + exception;
        lock (_entries)
            _entries.Add(line);
    }
}
