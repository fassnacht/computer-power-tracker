using Cpt.Collectors;
using Cpt.Core.Configuration;
using Cpt.Core.Estimation;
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
/// (key, value, unit, component, name) for detailed inspection. Warnings — failed collectors,
/// duplicate sensor keys and plausibility-guard zero episodes (ticket #78) — are emitted
/// independently of the cycle level; ticket #19 keeps them from spamming the log: the first
/// occurrence of each distinct condition is logged immediately, identical repeats are
/// suppressed and re-reported with a repeat count after an
/// exponentially growing backoff, and a condition that changes or clears re-surfaces with a
/// fresh warning (see <see cref="RepeatWarningGate{TKey}"/>). The minimum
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
/// registered (mqtt.host configured), every cycle's sensor set — the FILTERED set plus the
/// ticket #7 estimation sensor — is additionally handed to it via <see cref="ISensorPublisher.Enqueue"/> — non-blocking, after the
/// duplicate-key guard below. Disabled configurations register a no-op publisher;
/// stdout-only runs never contact a broker. Ticket #42: the hand-off is a
/// <see cref="SensorBatch"/> — the cycle's sensors plus the names of the collectors that
/// failed this cycle — so the batch observers (Home Assistant discovery) can distinguish
/// a collector failure from vanished sensors and suppress absence-driven entity removal
/// while a collector is failing.
/// </para>
/// <para>
/// <b>Filter pipeline (ticket #6):</b> each cycle's merged set passes through
/// <see cref="FilterService"/> (component toggles → include/exclude globs →
/// per-sensor overrides → default dedup rules) BEFORE everything downstream — the
/// stdout table, the per-sensor debug lines and the publisher hand-off all see the
/// filtered set (the published set is the filtered, deduped set; the ticket #7
/// estimation consumes it). The product is POWER-ONLY (ticket #45): every sensor is
/// Power-type, so the pipeline's former sensor-type allow-list stage was removed with
/// the cut (a stale <c>sensor_filters.types</c> key is warned + inert at the loader).
/// The pipeline is pure; its diagnostics (unknown/invalid override keys and values,
/// malformed globs, topic-key collisions, dedup suppressions) are logged here — each
/// distinct condition key at most ONCE PER RUN (hardware varies per machine, but a
/// condition recurring across cycles is the same condition, not a new one).
/// </para>
/// <para>
/// <b>Power estimation (ticket #7):</b> after the filter pipeline, the cycle feeds
/// <see cref="PowerEstimator"/> (config <c>estimation</c>: enabled switch,
/// <c>vrm_efficiency</c>, <c>fixed_watts</c> — read once at construction, same
/// no-hot-reload posture): estimate = (sum of the power sensors / vrm_efficiency) +
/// fixed watts, injected back into the cycle's set as a REGULAR sensor
/// (<c>motherboard-0.estimated_total_power</c>, Power type → unit W, HA device class
/// <c>power</c>, state class <c>measurement</c>) — the stdout table, the debug lines
/// and the publisher/HA discovery all see it like any other sensor, no further
/// wiring. The estimation INPUT is the publishable set (the filtered set minus the
/// raw duplicate keys — a registration bug must not inflate the estimate with what
/// the publisher drops). No power sensors → fixed watts only + a Warning diagnostic:
/// the estimator reports conditions as data (pure/stateless), this worker owns the
/// logging policy — each distinct condition key at most ONCE PER RUN, the same
/// posture as the filter diagnostics.
/// </para>
/// <para>
/// <b>Plausibility guard (ticket #78):</b> the #53 machine session proved the
/// zero-filled-read failure class — LibreHardwareMonitor zero-fills failed reads
/// (absent PawnIO ring0 driver, or a driver device that denies the non-elevated
/// token), so a power group can publish fabricated 0.0 W that the Value API cannot
/// distinguish from a genuine zero. The guard (<see cref="PowerPlausibilityGuard"/>,
/// owned by this loop — the collectors stay stateless per cycle) watches the FILTERED
/// set per component group: when ALL of a group's published sensors read EXACTLY 0.0 W
/// for <see cref="PowerPlausibilityGuard.ConsecutiveZeroCycles"/> consecutive completed
/// collections (K = 3; incomplete collections per #42 are transparent — no evidence,
/// no state change), it releases ONE warning per episode through the #19 gate above.
/// WARN-ONLY v1: the sensor set is never touched — the readings keep publishing
/// (estimation keeps consuming them; zeros undercount, documented behavior).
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

    /// <summary>
    /// The estimation config snapshot (ticket #7: <c>estimation.enabled</c>,
    /// <c>vrm_efficiency</c>, <c>fixed_watts</c>), read once at construction — same
    /// no-hot-reload posture as the interval and the filter config.
    /// </summary>
    private readonly EstimationOptions _estimationOptions;

    // Ticket #6: filter diagnostic condition keys already reported this run (the
    // once-per-condition-key logging policy — see LogFilterDiagnostics). Only the
    // sampling loop thread touches these; the lock mirrors the collectors'
    // DebugOnceLogger posture (defensive, cheap).
    private readonly HashSet<string> _loggedFilterDiagnostics = new(StringComparer.Ordinal);
    private readonly Lock _filterDiagnosticGate = new();

    // Ticket #7: estimation diagnostic condition keys already reported this run —
    // the same once-per-condition-key policy as above (a machine without power
    // sensors must not spam the log every cycle). See LogEstimationDiagnostics.
    private readonly HashSet<string> _loggedEstimationDiagnostics = new(StringComparer.Ordinal);
    private readonly Lock _estimationDiagnosticGate = new();

    // Ticket #19: repeat-aware dedup/backoff for the merge warnings (failed collectors,
    // duplicate sensor keys) — the same lock-guarded condition-set pattern as the gates
    // above and the collectors' WarningOnceLogger, extended with the repeat count +
    // backoff the issue asks for. The failure gate keys on the (name, message) tuple:
    // a changed failure message is a new condition and re-surfaces on its own.
    private readonly RepeatWarningGate<(string Name, string Message)> _collectorFailureWarnings = new();

    // Ticket #19: the same gate for the duplicate-keys warning — the condition is the set
    // of duplicate keys (one joined key); a changed set (key added/removed) re-surfaces
    // as a new condition.
    private readonly RepeatWarningGate<string> _duplicateKeyWarnings = new();

    // Ticket #78 (F2a): the plausibility guard — a small dedicated component this loop
    // owns (the collectors are deliberately stateless per cycle, so the K-cycle state
    // lives here). Warn-only: one warning per episode (via the same #19 gate) when a
    // group's published sensors ALL read exactly 0.0 W for K consecutive completed
    // collections — the #53 zero-filled-read failure class. Incomplete collections
    // (#42) are transparent to it.
    private readonly PowerPlausibilityGuard _plausibilityGuard = new();

    /// <summary>
    /// Ticket #78: the plausibility guard's warning message (logged once per episode —
    /// first occurrence, then #19 backoff re-reports with the suppressed count). Hedged
    /// per #56's never-blame-definitively philosophy: "suspect zero-filled readings"
    /// (the established #56/#71 phrase), never a definitive cause — the two possible
    /// causes are the #53 machine-proven ones (driver absent; driver device denying the
    /// non-elevated token). The warn-only clause matters: the zeros keep publishing, so
    /// the message must not suggest they were dropped.
    /// </summary>
    private const string ZeroEpisodeMessage =
        "Power group '{Group}': all {SensorCount} published sensor(s) read exactly 0.0 W for " +
        "{ZeroCycleCount} consecutive sampling cycles — suspect zero-filled readings, not measured 0 W: " +
        "a failed hardware read can surface as 0 W instead of failing. Possible causes: the PawnIO ring0 " +
        "driver is not installed (CPU-side reads — install from https://pawnio.eu, see the README) or this " +
        "process runs non-elevated (the driver device denies non-admin access — run as administrator). " +
        "The readings keep being published (warn-only — no suppression).";

    private int _cycles;

    /// <summary>
    /// DI constructor: the sampling period comes from <c>collector.interval_seconds</c>
    /// (read once — no hot reload; a restart applies changes); the filter and estimation
    /// configs from the same snapshot.
    /// </summary>
    public SamplingWorker(
        IEnumerable<ISensorCollector> collectors,
        IOptions<AppOptions> options,
        ILogger<SamplingWorker> logger,
        ISensorPublisher? publisher = null)
        : this(collectors, GetSamplingPeriod(options), logger, publisher, options.Value.Collector, options.Value.Estimation)
    {
    }

    /// <summary>
    /// Test seam: explicit sampling period instead of the configured one (tests run with
    /// sub-second periods; config validation keeps production intervals ≥ 1 s). The filter
    /// config defaults to the built-in defaults (pass-through) when not provided. The
    /// ESTIMATION config defaults to DISABLED when not provided — the pre-ticket-#7 loop
    /// behavior is what the existing wiring tests pin, and production always passes the
    /// config section via the DI constructor (tests that exercise the estimation pass
    /// <see cref="EstimationOptions"/> explicitly).
    /// </summary>
    internal SamplingWorker(
        IEnumerable<ISensorCollector> collectors,
        TimeSpan samplingPeriod,
        ILogger<SamplingWorker> logger,
        ISensorPublisher? publisher = null,
        CollectorOptions? collectorOptions = null,
        EstimationOptions? estimationOptions = null)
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
        _estimationOptions = estimationOptions ?? new EstimationOptions { Enabled = false };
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
    /// Runs one sampling cycle: read + merge (failures and duplicate keys warned, deduped
    /// and backed off per ticket #19), filter
    /// (ticket #6 — toggles/patterns/overrides/dedup, diagnostics logged once per run),
    /// estimate (ticket #7 — the estimation sensor joins the cycle's set as a regular
    /// sensor, diagnostics logged once per run), then log the cycle table at Information
    /// and per-sensor detail at Debug. Everything downstream of the merge sees the
    /// filtered + estimated set.
    /// </summary>
    private async Task RunCycleAsync(CancellationToken cancellationToken)
    {
        var cycle = ++_cycles;
        var outcome = await SensorSampler.SampleOnceAsync(_collectors, cancellationToken).ConfigureAwait(false);

        // Ticket #19: failed-collector warnings are deduplicated/backed off — the first
        // occurrence of each (name, message) condition is logged immediately, identical
        // repeats are suppressed and re-reported with a repeat count after an exponentially
        // growing backoff; a condition that stops failing is forgotten, so a later failure
        // re-surfaces with a fresh warning. Processed even when no collector failed this
        // cycle — that is how a cleared condition gets forgotten.
        List<(string Name, string Message)> failureConditions =
            [.. outcome.FailedCollectors.Select(failure => (failure.Name, failure.Message))];
        foreach (var decision in _collectorFailureWarnings.Process(failureConditions))
        {
            var (name, message) = decision.Key;
            if (decision.SuppressedRepeats == 0)
            {
                _logger.LogWarning(
                    "Collector '{Name}' failed to read sensors: {Message}",
                    name,
                    message);
            }
            else
            {
                // Backoff re-report: the count is the number of suppressed identical
                // occurrences since the last report (always ≥ FirstRepeatGapCycles = 10,
                // so the plural "times" is exact).
                _logger.LogWarning(
                    "Collector '{Name}' failed to read sensors: {Message} (repeated {RepeatCount} times)",
                    name,
                    message,
                    decision.SuppressedRepeats);
            }
        }

        // Same guard as --list-sensors: duplicate keys would later produce duplicate MQTT
        // topics and Home Assistant entities. Ticket #19: the condition is the set of
        // duplicate keys (joined) — an unchanged set is suppressed until the backoff
        // elapses (then re-reported with the repeat count); a changed set is a new condition
        // and warns immediately. Processed even when empty so a cleared condition is
        // forgotten and re-surfaces fresh if the keys collide again.
        string[] duplicateConditions = outcome.DuplicateKeys.Count > 0
            ? [string.Join(", ", outcome.DuplicateKeys)]
            : [];
        foreach (var decision in _duplicateKeyWarnings.Process(duplicateConditions))
        {
            if (decision.SuppressedRepeats == 0)
            {
                _logger.LogWarning(
                    "Duplicate sensor keys across collectors: {Keys}",
                    decision.Key);
            }
            else
            {
                _logger.LogWarning(
                    "Duplicate sensor keys across collectors: {Keys} (repeated {RepeatCount} times)",
                    decision.Key,
                    decision.SuppressedRepeats);
            }
        }

        // Ticket #6: the filter pipeline between collection and everything downstream —
        // the stdout table, the per-sensor debug lines and the publisher hand-off all see
        // the FILTERED set. Pure call; the host owns the logging policy (below).
        var filterResult = FilterService.Filter(outcome.Sensors, _collectorOptions);
        LogFilterDiagnostics(filterResult.Diagnostics);
        var filteredSensors = filterResult.Sensors;

        // Ticket #78 (F2a): the plausibility guard — the #53 zero-filled-read failure class
        // (LHM zero-fills failed reads: absent PawnIO driver, or a device that denies the
        // non-elevated token) publishes fabricated 0.0 W that the Value API cannot
        // distinguish from a genuine zero. The guard watches the FILTERED set (the
        // collector readings — the derived estimation sensor is not a reading and must
        // not mask a zero-filled motherboard group) per component group and releases one
        // warning per episode through the #19 gate. WARN-ONLY: the sensor set is never
        // touched — the readings keep publishing (estimation keeps consuming them).
        // Incomplete collections (#42: any collector failed) are transparent — no
        // evidence, no state change.
        foreach (var warning in _plausibilityGuard.Evaluate(filteredSensors, outcome.FailedCollectors.Count == 0))
        {
            if (warning.SuppressedRepeats == 0)
            {
                _logger.LogWarning(
                    ZeroEpisodeMessage,
                    warning.Group.ToKey(),
                    warning.SensorCount,
                    warning.ZeroCycleCount);
            }
            else
            {
                // Backoff re-report: the count is the number of suppressed identical
                // occurrences since the last report (always ≥ FirstRepeatGapCycles = 10,
                // so the plural "times" is exact) — same #19 posture as the gates above.
                _logger.LogWarning(
                    ZeroEpisodeMessage + " (repeated {RepeatCount} times)",
                    warning.Group.ToKey(),
                    warning.SensorCount,
                    warning.ZeroCycleCount,
                    warning.SuppressedRepeats);
            }
        }

        // Ticket #7: the power estimation consumes the POST-FILTER set (the filter
        // pipeline's dedup rules already removed the double-counted sensors — the
        // ticket's "deduplicated sum"). The estimation INPUT is the PUBLISHABLE set:
        // the filtered set minus the raw duplicate keys (two collectors claiming one
        // key is a registration bug warned about above — the estimate must not
        // double-count what the publisher drops). Pure call; the host owns the
        // logging policy (below), the estimator is stateless.
        var estimation = PowerEstimator.Estimate(
            ForPublishing(filteredSensors, outcome.DuplicateKeys),
            _estimationOptions);
        LogEstimationDiagnostics(estimation.Diagnostics);

        // The estimation sensor joins the cycle's set as a REGULAR sensor — the table,
        // the debug lines and the publisher hand-off below all see it like any other
        // sensor (no further wiring: unit W / HA device class power / state class
        // measurement derive from its Power type).
        IReadOnlyList<HardwareSensor> sensors;
        if (estimation.Sensor is { } estimatedSensor)
        {
            sensors = [.. filteredSensors, estimatedSensor];
        }
        else
        {
            sensors = filteredSensors;
        }

        // Ticket #4: hand this cycle's sensors to the publishing path (non-blocking; the
        // publisher buffers while the broker is unreachable). The duplicate-key guard applies
        // here too (carried over from the --list-sensors TODO): sensors whose key is claimed
        // by more than one collector are NOT published — the warning above is the
        // user-facing signal. The estimation sensor's key is fixed and collision-checked
        // by the estimator against its INPUT, so it normally survives this guard —
        // pathological edge: TWO collectors claiming `motherboard-0.estimated_total_power`
        // in the RAW set put the key into duplicateKeys, which blinds the estimator's
        // collision check (the claimants are stripped from its input) and makes this guard
        // drop the injected estimate too. The outcome stays safe (no duplicate topic; the
        // duplicate-key warning above already fired; the stdout table still shows the
        // estimate) — it needs a hardware label sanitizing to the exact slug, claimed twice.
        // Skipped while shutting down: a cancelled cycle must not start new publish work.
        // Ticket #42: the hand-off is a SensorBatch carrying the collection-completeness
        // context — the names of the collectors that failed THIS cycle (the warnings above
        // stay the user-facing signal) — so the batch observers (Home Assistant discovery)
        // can distinguish a collector failure from vanished sensors and suppress their
        // absence counting while a collector is failing.
        if (_publisher is { IsEnabled: true } && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                _publisher.Enqueue(new SensorBatch(
                    ForPublishing(sensors, outcome.DuplicateKeys),
                    [.. outcome.FailedCollectors.Select(failure => failure.Name)]));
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

        if (filteredSensors.Count == 0)
        {
            // Review N2 (ticket #6): distinguish "the collectors reported nothing"
            // from "the filter dropped everything" — a machine whose sensors are
            // ALL filtered out (e.g. an aggressive exclude glob, a disabled
            // component group) publishes nothing, and the log must explain why.
            // The messages describe the FILTERED set; the estimation sensor
            // (ticket #7) is appended regardless, so the cycle table below may
            // still carry the estimate alone (the zero-power-sensors warning
            // explains it).
            if (outcome.Sensors.Count > 0)
            {
                _logger.LogInformation(
                    "Cycle {Cycle}: no sensors after filtering ({FilteredOut} filtered out).",
                    cycle,
                    outcome.Sensors.Count);
            }
            else
            {
                _logger.LogInformation("Cycle {Cycle}: no sensors reported.", cycle);
            }

            if (sensors.Count == 0)
            {
                return; // no estimation injected: the cycle's user-visible output ends here
            }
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
    /// Ticket #7 logging policy for the estimation's diagnostics: each distinct
    /// <see cref="EstimationDiagnostic.ConditionKey"/> is logged at most ONCE PER RUN —
    /// the same posture as the filter diagnostics (a machine without power sensors, or
    /// an invalid config value, recurs every cycle but must not spam the log). Every
    /// estimation diagnostic is Warning-severity (see <see cref="EstimationDiagnostic"/>'s
    /// remarks); the estimator stays pure (it reports conditions as data), this is
    /// where they reach the log.
    /// </summary>
    private void LogEstimationDiagnostics(IReadOnlyList<EstimationDiagnostic> diagnostics)
    {
        foreach (var diagnostic in diagnostics)
        {
            bool firstOfRun;
            lock (_estimationDiagnosticGate)
            {
                firstOfRun = _loggedEstimationDiagnostics.Add(diagnostic.ConditionKey);
            }

            if (!firstOfRun)
            {
                continue;
            }

            // The message is a ready-to-log string built by the estimator (config values
            // like fixed-watt components and efficiency numbers are echoed — they are
            // not secrets); the single-placeholder template keeps any braces inside it
            // from being reinterpreted (same posture as the filter diagnostics).
            _logger.LogWarning("{Message}", diagnostic.Message);
        }
    }

    /// <summary>
    /// Ticket #4 duplicate-key guard for the publishing path: sensors whose key is claimed
    /// by more than one collector are dropped (same guard as <c>--list-sensors</c> via
    /// <see cref="SensorSampler.FindDuplicateKeys"/> — duplicate keys would produce duplicate
    /// MQTT topics and Home Assistant entities). The cycle warning above stays the
    /// user-facing signal; publishing simply skips the ambiguous keys. Ticket #6: the guard
    /// runs on the FILTERED set (the duplicate keys are still computed from the raw set —
    /// a registration bug is a registration bug, filters or not). Ticket #7: the guard
    /// doubles as the estimation INPUT filter — the estimate must not count what the
    /// publisher drops.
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
