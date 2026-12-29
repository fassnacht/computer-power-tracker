using System.Diagnostics;
using Cpt.Collectors;
using Cpt.Core.Sensors;
using Cpt.Host;
using Microsoft.Extensions.Logging;

namespace Cpt.Tests.Sampling;

/// <summary>
/// Shared test doubles for the sampling-loop tests (ticket #14): a configurable stub
/// collector, a capturing <see cref="ILogger{TCategoryName}"/> and a polling wait helper.
/// Kept deliberately small — no mocking frameworks.
/// </summary>
internal static class SamplingTestDoubles
{
    /// <summary>
    /// Builds a sensor with the given key/metadata (value formatting is not asserted).
    /// <paramref name="kind"/> defaults to <see cref="SensorKind.Hardware"/> (the
    /// collector-produced posture — every collector sensor is hardware); ticket #88 tests
    /// pass <see cref="SensorKind.Calculated"/> / <see cref="SensorKind.Estimated"/>
    /// explicitly.
    /// </summary>
    public static HardwareSensor Sensor(
        string key,
        ComponentGroup component,
        SensorType type,
        double value = 1.0,
        string? name = null,
        SensorKind kind = SensorKind.Hardware) => new()
        {
            Key = key,
            Component = component,
            Type = type,
            Kind = kind,
            Value = value,
            Name = name ?? key,
        };

    /// <summary>
    /// Polls <paramref name="condition"/> every 10 ms until it holds; throws after
    /// <paramref name="timeoutMilliseconds"/> so a broken loop fails fast instead of
    /// hanging the test run.
    /// </summary>
    public static async Task WaitUntilAsync(Func<bool> condition, int timeoutMilliseconds = 3000, string? because = null)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.ElapsedMilliseconds > timeoutMilliseconds)
            {
                throw new TimeoutException(
                    $"Condition not met within {timeoutMilliseconds} ms{(because is null ? "." : $": {because}.")}");
            }

            await Task.Delay(10);
        }
    }
}

/// <summary>
/// Configurable <see cref="ISensorCollector"/> stub: returns the given sensors, throws the
/// given exception, or delays — and counts reads so loop pacing can be asserted.
/// </summary>
internal sealed class StubSensorCollector : ISensorCollector
{
    private readonly Func<CancellationToken, Task<IReadOnlyList<HardwareSensor>>> _read;
    private int _readCount;

    public StubSensorCollector(string name, Func<CancellationToken, Task<IReadOnlyList<HardwareSensor>>> read)
    {
        Name = name;
        _read = read;
    }

    /// <summary>Stub returning a fixed sensor set.</summary>
    public StubSensorCollector(string name, params HardwareSensor[] sensors)
        : this(name, _ => Task.FromResult<IReadOnlyList<HardwareSensor>>(sensors))
    {
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <summary>How many times <see cref="ReadAsync"/> was called (thread-safe).</summary>
    public int ReadCount => Volatile.Read(ref _readCount);

    /// <inheritdoc />
    public Task<IReadOnlyList<HardwareSensor>> ReadAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _readCount);
        return _read(cancellationToken);
    }
}

/// <summary>
/// Captures every logged event (level + rendered message) so worker output can be asserted
/// without a real logger. Filtering is NOT simulated here — level filtering happens in the
/// Serilog pipeline (see <see cref="LoggingSetupTests"/>).
/// </summary>
internal sealed class CapturingLogger : ILogger<SamplingWorker>
{
    private readonly List<(LogLevel Level, string Message)> _entries = [];
    private readonly Lock _lock = new();

    /// <summary>Captured entries in emission order (snapshot).</summary>
    public IReadOnlyList<(LogLevel Level, string Message)> Entries
    {
        get
        {
            lock (_lock)
            {
                return _entries.ToList();
            }
        }
    }

    /// <inheritdoc />
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    /// <inheritdoc />
    public bool IsEnabled(LogLevel logLevel) => true;

    /// <inheritdoc />
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_lock)
        {
            _entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
