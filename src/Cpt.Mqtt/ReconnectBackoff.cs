namespace Cpt.Mqtt;

/// <summary>
/// Exponential backoff with jitter for MQTT reconnects (ticket #4): attempt <c>n</c> waits
/// <c>min(MaxDelay, InitialDelay * 2^n)</c>, scaled by a jitter factor of ±<see cref="JitterFactor"/>
/// (full-ish jitter around the exponential base so a fleet of trackers reconnecting after a
/// broker restart does not stampede in lockstep). The random source is injectable, so tests
/// get deterministic delays; call <see cref="GetNextDelay"/> once per failed attempt and
/// <see cref="Reset"/> after a successful connect — a long-lived connection that drops later
/// then starts over at <see cref="InitialDelay"/> instead of inheriting a huge backoff.
/// </summary>
public sealed class ReconnectBackoff
{
    /// <summary>Growth cap for the exponent so <c>InitialDelay * 2^attempt</c> can never overflow
    /// (2^50 ms ≈ 36 years — any sane <see cref="MaxDelay"/> cap is reached far earlier).</summary>
    private const int MaxDoublings = 50;

    private readonly Func<double> _random;
    private int _attempt;

    /// <summary>Delay of the first attempt (attempt 0); every subsequent attempt doubles it.</summary>
    public TimeSpan InitialDelay { get; }

    /// <summary>Upper bound for any single delay (jitter never exceeds it).</summary>
    public TimeSpan MaxDelay { get; }

    /// <summary>Jitter amplitude in [0, 1]: delays land in <c>base * [1 - factor, 1 + factor)</c>.</summary>
    public double JitterFactor { get; }

    /// <param name="initialDelay">Delay of the first attempt; must be positive.</param>
    /// <param name="maxDelay">Cap for any single delay; must be ≥ <paramref name="initialDelay"/>.</param>
    /// <param name="jitterFactor">Jitter amplitude in [0, 1] (0 = deterministic delays).</param>
    /// <param name="random">
    /// Random source returning <c>[0, 1)</c> (injectable for deterministic tests; defaults to
    /// <see cref="Random.Shared"/>).
    /// </param>
    public ReconnectBackoff(TimeSpan initialDelay, TimeSpan maxDelay, double jitterFactor, Func<double>? random = null)
    {
        if (initialDelay <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(initialDelay), initialDelay, "The initial delay must be positive.");
        }

        if (maxDelay < initialDelay)
        {
            throw new ArgumentException($"The max delay ({maxDelay}) must be >= the initial delay ({initialDelay}).", nameof(maxDelay));
        }

        if (jitterFactor < 0d || jitterFactor > 1d)
        {
            throw new ArgumentOutOfRangeException(nameof(jitterFactor), jitterFactor, "The jitter factor must be within [0, 1].");
        }

        InitialDelay = initialDelay;
        MaxDelay = maxDelay;
        JitterFactor = jitterFactor;
        _random = random ?? Random.Shared.NextDouble;
    }

    /// <summary>Number of attempts consumed since the last <see cref="Reset"/> (0-based counter).</summary>
    public int Attempt => Volatile.Read(ref _attempt);

    /// <summary>
    /// Consumes the next attempt and returns its (capped, jittered) delay. Thread-safe: the
    /// sampling loop and the publisher loop never call this concurrently, but the counter is
    /// atomic anyway.
    /// </summary>
    public TimeSpan GetNextDelay()
    {
        var attempt = Interlocked.Increment(ref _attempt) - 1; // 0-based attempt just consumed
        var baseTicks = ScaleTicks(InitialDelay.Ticks, MaxDelay.Ticks, attempt);

        // Jitter: factor in [1 - JitterFactor, 1 + JitterFactor); clamp back into [0, MaxDelay].
        var jitter = 1d + JitterFactor * (2d * _random() - 1d);
        var ticks = (long)Math.Round(baseTicks * jitter);
        ticks = Math.Clamp(ticks, 0L, MaxDelay.Ticks);
        return TimeSpan.FromTicks(ticks);
    }

    /// <summary>Resets the attempt counter (call after a successful connect).</summary>
    public void Reset() => Interlocked.Exchange(ref _attempt, 0);

    private static long ScaleTicks(long initialTicks, long maxTicks, int attempt)
    {
        var ticks = initialTicks;
        var doublings = Math.Min(attempt, MaxDoublings);
        for (var i = 0; i < doublings; i++)
        {
            if (ticks >= maxTicks || ticks > long.MaxValue / 2)
            {
                break; // cap reached (or overflow guard) — stay at the cap
            }

            ticks *= 2;
        }

        return Math.Min(ticks, maxTicks);
    }
}
