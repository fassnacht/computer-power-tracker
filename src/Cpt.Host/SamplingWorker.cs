using Cpt.Collectors;
using Cpt.Core.Configuration;
using Cpt.Core.Filtering;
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
/// registered (mqtt.host configured), every cycle's FILTERED sensor set is additionally
/// handed to it via <see cref="ISensorPublisher.Enqueue"/> — non-blocking, after the
/// duplicate-key guard below. Disabled configurations register a no-op publisher;
/// stdout-only runs never contact a broker.
/// </para>
/// <para>
/// <b>Filter pipeline (ticket #6):</b> each cycle's merged set passes through
/// <see cref="FilterService"/> (component toggles → sensor-type allow-list → include/
/// exclude globs → per-sensor overrides → default dedup rules) BEFORE everything
/// downstream — the stdout table, the per-sensor debug lines and the publisher hand-off
/// all see the filtered set (the published set is the filtered, deduped set; Phase 5's
/// estimation will consume it). The DEFAULT posture is power-only (maintainer decision):
/// a config without <c>collector.sensor_filters.types</c> publishes Power-type sensors,
/// temperature/fan/voltage are opt-in. The pipeline is pure; its diagnostics (unknown/
/// invalid override keys and values, malformed globs, invalid type names, topic-key
/// collisions, dedup suppressions) are logged here — each distinct condition key at
/// most ONCE PER RUN (hardware varies per machine, but a condition recurring across
/// cycles is the same condition, not a new one).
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

    /// <summary>
    /// The filter pipeline's config snapshot (ticket #6: <c>collector.components</c>
    /// toggles + <c>collector.sensor_filters</c>), read once at construction — same
    /// no-hot-reload posture as the interval.
    /// </summary>
    private readonly CollectorOptions _collectorOptions;

    // Ticket #6: filter diagnostic condition keys already reported this run (the
    // once-per-condition-key logging policy — see LogFilterDiagnostics). Only the
    // sampling loop thread touches these; the lock mirrors the collectors'
    // DebugOnceLogger posture (defensive, cheap).
    private readonly HashSet<string> _loggedFilterDiagnostics = new(StringComparer.Ordinal);
    private readonly Lock _filterDiagnosticGate = new();

    private int _cycles;

    /// <summary>
    /// DI constructor: the sampling period comes from <c>collector.interval_seconds</c>
    /// (read once — no hot reload; a restart applies changes); the filter config from
    /// the same snapshot.
    /// </summary>
    public SamplingWorker(
        IEnumerable<ISensorCollector> collectors,
        IOptions<AppOptions> options,
        ILogger<SamplingWorker> logger,
        ISensorPublisher? publisher = null)
        : this(collectors, GetSamplingPeriod(options), logger, publisher, options.Value.Collector)
    {
    }

    /// <summary>
    /// Test seam: explicit sampling period instead of the configured one (tests run with
    /// sub-second periods; config validation keeps production intervals ≥ 1 s). The filter
    /// config defaults to the built-in defaults (pass-through) when not provided.
    /// </summary>
    internal SamplingWorker(
        IEnumerable<ISensorCollector> collectors,
        TimeSpan samplingPeriod,
        ILogger<SamplingWorker> logger,
        ISensorPublisher? publisher = null,
        CollectorOptions? collectorOptions = null)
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
        _collectorOptions = collectorOptions ?? new CollectorOptions();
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
    /// Runs one sampling cycle: read + merge (failures and duplicate keys warned), filter
    /// (ticket #6 — toggles/patterns/overrides/dedup, diagnostics logged once per run),
    /// then log the cycle table at Information and per-sensor detail at Debug. Everything
    /// downstream of the merge sees the filtered set.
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

        // Ticket #6: the filter pipeline between collection and everything downstream —
        // the stdout table, the per-sensor debug lines and the publisher hand-off all see
        // the FILTERED set. Pure call; the host owns the logging policy (below).
        var filterResult = FilterService.Filter(outcome.Sensors, _collectorOptions);
        LogFilterDiagnostics(filterResult.Diagnostics);
        var sensors = filterResult.Sensors;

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
                _publisher.Enqueue(ForPublishing(sensors, outcome.DuplicateKeys));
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

        if (sensors.Count == 0)
        {
            if (outcome.Sensors.Count > 0)
            {
                // Review N2 (ticket #6): distinguish "the collectors reported nothing"
                // from "the filter dropped everything" — with the power-only default
                // (maintainer decision), a machine without power sensors (e.g. no
                // RAPL) publishes nothing, and the log must explain why.
                _logger.LogInformation(
                    "Cycle {Cycle}: no sensors after filtering ({FilteredOut} filtered out).",
                    cycle,
                    outcome.Sensors.Count);
            }
            else
            {
                _logger.LogInformation("Cycle {Cycle}: no sensors reported.", cycle);
            }

            return;
        }

        // One event per cycle: summary line + the aligned table (the sink renders the
        // embedded newlines literally, so continuation lines follow without a prefix).
        _logger.LogInformation(
            "Cycle {Cycle}: {Count} sensor(s):\n{Table}",
            cycle,
            sensors.Count,
            SensorTableFormatter.Format(sensors));

        foreach (var sensor in sensors)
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
    /// Ticket #6 logging policy for the filter pipeline's diagnostics: each distinct
    /// <see cref="FilterDiagnostic.ConditionKey"/> is logged at most ONCE PER RUN —
    /// hardware varies per machine (an override for a sensor this machine does not
    /// report must not spam the log every cycle), but a condition recurring across
    /// cycles is the same condition, not a new one. The filter core stays pure (it
    /// reports diagnostics as data); this is where they reach the log.
    /// </summary>
    private void LogFilterDiagnostics(IReadOnlyList<FilterDiagnostic> diagnostics)
    {
        foreach (var diagnostic in diagnostics)
        {
            bool firstOfRun;
            lock (_filterDiagnosticGate)
            {
                firstOfRun = _loggedFilterDiagnostics.Add(diagnostic.ConditionKey);
            }

            if (!firstOfRun)
            {
                continue;
            }

            switch (diagnostic.Level)
            {
                case FilterDiagnosticLevel.Warning:
                    // The message is a ready-to-log string built by the pipeline (sensor
                    // keys / globs are config values, not secrets); the single-placeholder
                    // template keeps any braces inside it from being reinterpreted.
                    _logger.LogWarning("{Message}", diagnostic.Message);
                    break;
                case FilterDiagnosticLevel.Debug:
                    _logger.LogDebug("{Message}", diagnostic.Message);
                    break;
            }
        }
    }

    /// <summary>
    /// Ticket #4 duplicate-key guard for the publishing path: sensors whose key is claimed
    /// by more than one collector are dropped (same guard as <c>--list-sensors</c> via
    /// <see cref="SensorSampler.FindDuplicateKeys"/> — duplicate keys would produce duplicate
    /// MQTT topics and Home Assistant entities). The cycle warning above stays the
    /// user-facing signal; publishing simply skips the ambiguous keys. Ticket #6: the guard
    /// runs on the FILTERED set (the duplicate keys are still computed from the raw set —
    /// a registration bug is a registration bug, filters or not).
    /// </summary>
    private static IReadOnlyList<HardwareSensor> ForPublishing(
        IReadOnlyList<HardwareSensor> sensors,
        IReadOnlyList<string> duplicateKeys)
    {
        if (duplicateKeys.Count == 0)
        {
            return sensors;
        }

        var duplicates = duplicateKeys.ToHashSet(StringComparer.Ordinal);
        return sensors.Where(sensor => !duplicates.Contains(sensor.Key)).ToList();
    }
}
