using Cpt.Collectors;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.Mqtt;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cpt.Host;

/// <summary>
/// The sampling loop (ticket #14): every <c>collector.interval_seconds</c> it reads all
/// registered <see cref="ISensorCollector"/>s (via <see cref="SensorSampler"/>) and writes the
/// merged sensor set to stdout through the Serilog console sink.
/// <para>
/// <b>Output design:</b> each cycle logs exactly one <b>Information</b> event — a short cycle
/// summary followed by the aligned sensor table (reusing <see cref="SensorTableFormatter"/>,
/// the same shape as <c>--list-sensors</c>). When the configured minimum level allows
/// <c>debug</c>, every sensor is additionally logged as an individual <b>Debug</b> event
/// (key, value, unit, component, name) for detailed inspection. Warnings — failed collectors
/// and duplicate sensor keys — are emitted independently of the cycle level. The minimum
/// level itself comes from <c>logging.level</c> (see <see cref="LoggingSetup"/>).
/// </para>
/// <para>
/// <b>Interval:</b> the first cycle runs immediately at startup, then every
/// <c>collector.interval_seconds</c> (config-validated ≥ 1 s). The interval is read once when
/// the worker is constructed; changing it takes effect on restart (no hot reload).
/// </para>
/// <para>
/// <b>Shutdown:</b> Ctrl+C / SIGTERM cancels the host lifetime token; the periodic wait and
/// any in-flight collector read observe it promptly, the loop exits and the host disposes the
/// Serilog logger after all hosted services have stopped (AddSerilog <c>dispose: true</c>),
/// flushing the sink before exit (exit code 0). An in-progress cycle is abandoned rather than
/// finished when shutdown lands mid-read — reads receive the stopping token so nothing hangs.
/// </para>
/// <para>
/// <b>MQTT publishing (ticket #4):</b> when an enabled <see cref="ISensorPublisher"/> is
/// registered (mqtt.host configured), every cycle's merged sensor set is additionally handed
/// to it via <see cref="ISensorPublisher.Enqueue"/> — non-blocking, after the duplicate-key
/// guard below. Disabled configurations register a no-op publisher; stdout-only runs never
/// contact a broker.
/// </para>
/// </summary>
public sealed class SamplingWorker : BackgroundService
{
    private readonly IReadOnlyList<ISensorCollector> _collectors;
    private readonly TimeSpan _samplingPeriod;
    private readonly ILogger<SamplingWorker> _logger;

    /// <summary>
    /// The publishing target (ticket #4); <c>null</c> only for the legacy test seam —
    /// production DI always registers an <see cref="ISensorPublisher"/> (real or no-op).
    /// </summary>
    private readonly ISensorPublisher? _publisher;
    private int _cycles;

    /// <summary>
    /// DI constructor: the sampling period comes from <c>collector.interval_seconds</c>
    /// (read once — no hot reload; a restart applies changes).
    /// </summary>
    public SamplingWorker(
        IEnumerable<ISensorCollector> collectors,
        IOptions<AppOptions> options,
        ILogger<SamplingWorker> logger,
        ISensorPublisher? publisher = null)
        : this(collectors, GetSamplingPeriod(options), logger, publisher)
    {
    }

    /// <summary>
    /// Test seam: explicit sampling period instead of the configured one (tests run with
    /// sub-second periods; config validation keeps production intervals ≥ 1 s).
    /// </summary>
    internal SamplingWorker(
        IEnumerable<ISensorCollector> collectors,
        TimeSpan samplingPeriod,
        ILogger<SamplingWorker> logger,
        ISensorPublisher? publisher = null)
    {
        ArgumentNullException.ThrowIfNull(collectors);
        ArgumentNullException.ThrowIfNull(logger);
        if (samplingPeriod <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(samplingPeriod), samplingPeriod, "The sampling period must be positive.");
        }

        _collectors = collectors.ToList();
        _samplingPeriod = samplingPeriod;
        _logger = logger;
        _publisher = publisher;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_collectors.Count == 0)
        {
            // No platform collectors exist yet (tickets #3/#11) and fake hardware is off:
            // warn once at startup, then idle gracefully instead of spamming every cycle.
            _logger.LogWarning(
                "No hardware collectors are registered for this platform — nothing will be collected. " +
                "Enable 'collector.fake_hardware: true' to run with simulated sensors.");

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown.
            }

            return;
        }

        using var timer = new PeriodicTimer(_samplingPeriod);
        try
        {
            do
            {
                try
                {
                    await RunCycleAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One bad cycle must not kill the daemon: the default
                    // BackgroundServiceExceptionBehavior.StopHost would stop the host and
                    // exit non-zero, so absorb unexpected cycle failures (e.g. a collector
                    // emitting a sensor the formatter cannot render), log them at Error and
                    // continue with the next cycle. Cancellation still propagates (shutdown).
                    _logger.LogError(ex, "Sampling cycle {Cycle} failed; continuing with the next cycle.", _cycles);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C / SIGTERM: the host lifetime handles the signal, we just stop looping.
            // Serilog is flushed when the host disposes the logger (exit code 0).
        }
    }

    /// <summary>
    /// Runs one sampling cycle: read + merge (failures and duplicate keys warned), then log
    /// the cycle table at Information and per-sensor detail at Debug.
    /// </summary>
    private async Task RunCycleAsync(CancellationToken cancellationToken)
    {
        var cycle = ++_cycles;
        var outcome = await SensorSampler.SampleOnceAsync(_collectors, cancellationToken).ConfigureAwait(false);

        foreach (var failure in outcome.FailedCollectors)
        {
            // Same wording as the --list-sensors failure warning; repeated every cycle while
            // the collector keeps failing (no dedup/backoff in ticket #14 scope).
            _logger.LogWarning(
                "Collector '{Name}' failed to read sensors: {Message}",
                failure.Name,
                failure.Message);
        }

        if (outcome.DuplicateKeys.Count > 0)
        {
            // Same guard as --list-sensors: duplicate keys would later produce duplicate MQTT
            // topics and Home Assistant entities.
            _logger.LogWarning(
                "Duplicate sensor keys across collectors: {Keys}",
                string.Join(", ", outcome.DuplicateKeys));
        }

        // Ticket #4: hand this cycle's sensors to the publishing path (non-blocking; the
        // publisher buffers while the broker is unreachable). The duplicate-key guard applies
        // here too (carried over from the --list-sensors TODO): sensors whose key is claimed
        // by more than one collector are NOT published — the warning above is the
        // user-facing signal. Skipped while shutting down: a cancelled cycle must not start
        // new publish work.
        if (_publisher is { IsEnabled: true } && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                _publisher.Enqueue(ForPublishing(outcome));
            }
            catch (Exception ex)
            {
                // A payload-build bug (e.g. a sensor the publisher cannot map) must not kill
                // the cycle's user-visible output: warn and let the table print below — the
                // next cycle retries. (The ExecuteAsync guard stays the last resort.)
                _logger.LogWarning(
                    ex,
                    "Failed to hand cycle {Cycle}'s sensors to the publisher; continuing.",
                    cycle);
            }
        }

        if (outcome.Sensors.Count == 0)
        {
            _logger.LogInformation("Cycle {Cycle}: no sensors reported.", cycle);
            return;
        }

        // One event per cycle: summary line + the aligned table (the sink renders the
        // embedded newlines literally, so continuation lines follow without a prefix).
        _logger.LogInformation(
            "Cycle {Cycle}: {Count} sensor(s):\n{Table}",
            cycle,
            outcome.Sensors.Count,
            SensorTableFormatter.Format(outcome.Sensors));

        foreach (var sensor in outcome.Sensors)
        {
            // Per-sensor detail, only visible when logging.level allows debug. Values go
            // through the shared SensorTableFormatter.FormatValue so the debug lines can
            // never diverge from the table (rounding + negative-zero normalization).
            _logger.LogDebug(
                "{Key} = {Value} {Unit} ({Component}) — {Name}",
                sensor.Key,
                SensorTableFormatter.FormatValue(sensor.Value),
                sensor.Unit,
                sensor.Component.ToKey(),
                sensor.Name);
        }
    }

    private static TimeSpan GetSamplingPeriod(IOptions<AppOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return TimeSpan.FromSeconds(options.Value.Collector.IntervalSeconds);
    }

    /// <summary>
    /// Ticket #4 duplicate-key guard for the publishing path: sensors whose key is claimed
    /// by more than one collector are dropped (same guard as <c>--list-sensors</c> via
    /// <see cref="SensorSampler.FindDuplicateKeys"/> — duplicate keys would produce duplicate
    /// MQTT topics and Home Assistant entities). The cycle warning above stays the
    /// user-facing signal; publishing simply skips the ambiguous keys.
    /// </summary>
    private static IReadOnlyList<HardwareSensor> ForPublishing(SamplingOutcome outcome)
    {
        if (outcome.DuplicateKeys.Count == 0)
        {
            return outcome.Sensors;
        }

        var duplicates = outcome.DuplicateKeys.ToHashSet(StringComparer.Ordinal);
        return outcome.Sensors.Where(sensor => !duplicates.Contains(sensor.Key)).ToList();
    }
}
