using Microsoft.Extensions.Logging;
using Moq;
using StackExchange.Redis;

namespace DocumentAssistant.Tests.Caching;

internal sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

internal sealed class RecordingLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) =>
        Entries.Add((logLevel, formatter(state, exception), exception));
}

/// <summary>Makes every async command on a mocked <see cref="IDatabase"/> fail, whichever overload is called.</summary>
internal sealed class FailingCommands(Exception exception) : DefaultValueProvider
{
    protected override object GetDefaultValue(Type type, Mock mock)
    {
        if (type == typeof(Task<bool>)) return Task.FromException<bool>(exception);
        if (type == typeof(Task<long>)) return Task.FromException<long>(exception);
        if (type == typeof(Task<RedisValue>)) return Task.FromException<RedisValue>(exception);
        throw new NotSupportedException($"No failing result for {type}");
    }
}
