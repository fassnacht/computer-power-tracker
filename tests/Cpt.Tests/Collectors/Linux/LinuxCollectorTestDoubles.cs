using Cpt.Collectors.Linux;
using Microsoft.Extensions.Logging;

namespace Cpt.Tests.Collectors.Linux;

/// <summary>
/// Shared test doubles for the Linux collector tests (ticket #3): a capturing
/// <see cref="ILogger{TCategoryName}"/>, an advanceable <see cref="TimeProvider"/> and a
/// programmable <see cref="IProcessRunner"/>. Kept deliberately small — no mocking frameworks
/// (same approach as the sampling-loop doubles). Unit tests never spawn a real process.
/// </summary>

/// <summary>Captures every logged event (level + rendered message) for dedup assertions.</summary>
internal sealed class CapturingLogger<TCategoryName> : ILogger<TCategoryName>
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

/// <summary>
/// Advanceable <see cref="TimeProvider"/> for the RAPL delta math: ticks are TimeSpan ticks
/// (10^7 per second), so <see cref="Advance"/> maps directly onto the timestamp scale. The
/// frequency is injectable so tests can simulate a broken provider (non-positive frequency —
/// the rapl:bad-clock branch).
/// </summary>
internal sealed class FakeTimeProvider : TimeProvider
{
    private readonly long _frequency;
    private long _ticks;

    /// <param name="frequency">
    /// Ticks per second (default: real TimeSpan scale). Pass 0 or a negative value to exercise
    /// the collector's bad-clock defense.
    /// </param>
    public FakeTimeProvider(long frequency = TimeSpan.TicksPerSecond) => _frequency = frequency;

    /// <inheritdoc />
    public override long GetTimestamp() => Volatile.Read(ref _ticks);

    /// <inheritdoc />
    public override long TimestampFrequency => _frequency;

    /// <inheritdoc />
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(Volatile.Read(ref _ticks));

    /// <summary>Moves the clock forward (monotonic — like the real provider).</summary>
    public void Advance(TimeSpan delta) => Interlocked.Add(ref _ticks, delta.Ticks);
}

/// <summary>
/// Programmable <see cref="IProcessRunner"/>: returns a canned stdout (or <c>null</c> for
/// "unavailable") and records every call so the nvidia-smi invocation can be asserted.
/// </summary>
internal sealed class FakeProcessRunner : IProcessRunner
{
    private readonly Func<string, IReadOnlyList<string>, TimeSpan, CancellationToken, Task<string?>> _run;

    /// <summary>Runner that always returns <paramref name="stdout"/> (<c>null</c> = unavailable).</summary>
    public FakeProcessRunner(string? stdout)
    {
        _run = (_, _, _, _) => Task.FromResult(stdout);
    }

    /// <summary>Runner with custom behavior (e.g. cancellation propagation).</summary>
    public FakeProcessRunner(Func<string, IReadOnlyList<string>, TimeSpan, CancellationToken, Task<string?>> run)
    {
        _run = run;
    }

    /// <summary>Recorded calls in order.</summary>
    public List<(string FileName, IReadOnlyList<string> Arguments, TimeSpan Timeout)> Calls { get; } = [];

    /// <inheritdoc />
    public async Task<string?> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Calls.Add((fileName, arguments, timeout));
        return await _run(fileName, arguments, timeout, cancellationToken).ConfigureAwait(false);
    }
}
