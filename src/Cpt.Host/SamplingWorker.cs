using System.Globalization;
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
/// formula engine's calculated overall (ticket #87), narrowed by the publish defaults
/// (ticket #88) — is additionally handed to it via <see cref="ISensorPublisher.Enqueue"/> — non-blocking, after the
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
/// filtered set (the published set is the filtered, deduped set; the ticket #87
/// formula engine consumes it). The product is POWER-ONLY (ticket #45): every sensor is
/// Power-type, so the pipeline's former sensor-type allow-list stage was removed with
/// the cut (a stale <c>sensor_filters.types</c> key is warned + inert at the loader).
/// The pipeline is pure; its diagnostics (unknown/invalid override keys and values,
/// malformed globs, topic-key collisions, dedup suppressions) are logged here — each
/// distinct condition key at most ONCE PER RUN (hardware varies per machine, but a
/// condition recurring across cycles is the same condition, not a new one).
/// </para>
/// <para>
/// <b>Formula engine (tickets #86/#87):</b> after the filter pipeline, the cycle
/// resolves the 1:1 alias parts (<c>aliases</c> config, #83/#85) via
/// <see cref="SensorAliasResolver"/> against the PUBLISHABLE set (the filtered set
/// minus the raw duplicate keys — a registration bug must not feed the formula what
/// the publisher drops) and evaluates the fixed formula (<see cref="FormulaEngine"/>,
/// #86; config <c>estimation</c>: enabled switch, <c>vrm_efficiency</c>,
/// <c>fixed_watts</c> — read once at construction, same no-hot-reload posture). The
/// engine consumes BOTH from ONE cycle's set (its value-source contract). #116
/// (cpu-gated overall): <c>cpu_power</c> is the MANDATORY part — once IT resolves,
/// the overall is injected as a REGULAR sensor
/// (<c>calculated.system.overall</c> — the #84 calculated contract; Power type →
/// unit W, HA device class <c>power</c>, state class <c>measurement</c>, kind
/// <see cref="SensorKind.Calculated"/>) — the stdout table, the debug lines and the
/// publisher/HA discovery all see it like any other sensor, no further wiring. An
/// unresolved OPTIONAL part (e.g. <c>gpu_power</c>) never blocks: it is EXCLUDED
/// from the measured sum (contributes 0 W) and warns once through the #19 gate.
/// The mandatory part unresolved → publish NOTHING (no overall, no zero-fill, no
/// fabrication — #53) + a blocking warning; every warning's advice is distinguished
/// by state (no-mapping: add an alias; mapped-but-absent: check
/// hardware/config) and by #116's gating (required: NOT published; optional:
/// computed WITHOUT it); a non-finite result is suppressed + warned (non-finite
/// values must never reach the state payload). Invalid fixed-watt entries and a
/// topic-key collision with the overall key are warned ONCE PER RUN (the same
/// posture as the filter diagnostics). The retired sum-all estimator (#87): the old
/// <c>motherboard-0.estimated_total_power</c> is GONE — this sensor replaces it
/// (breaking, no migration; the meaning changed from "sum of all power sensors" to
/// "fixed formula over the ONE mapped sensor per part").
/// </para>
/// <para>
/// <b>Publish defaults (ticket #88):</b> the last stage before the downstream output —
/// the stdout table, the per-sensor debug lines and the publisher hand-off — is the
/// publish gate (<see cref="PublishSelector"/>, config <c>publish</c>: <c>hardware</c>,
/// <c>aliases</c>, <c>calculated</c>): the DEFAULT publish set is {aliased hardware
/// sensors} ∪ {calculated sensors}; the raw UNALIASED hardware sensors are off unless
/// <c>publish.hardware: true</c> (the toggle governs the RAW sensors only — the aliased
/// ones ride <c>publish.aliases</c>, so nothing is ever double-published). Estimated
/// values feed the formula only — there is no publish toggle for them (Dec 29 decision).
/// The gate is purely downstream: everything above it (filter diagnostics, plausibility
/// guard, formula engine) sees the PRE-gate sets. When the gate empties the cycle
/// (sensors survived filtering but none publishes), the log says so instead of printing
/// an unexplained empty table (the #6 review N2 discipline, extended to the publish set).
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
/// (the formula keeps consuming them; zeros undercount, documented behavior).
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
    /// The estimation config snapshot (tickets #86/#87: <c>estimation.enabled</c>,
    /// <c>vrm_efficiency</c>, <c>fixed_watts</c>), read once at construction — same
    /// no-hot-reload posture as the interval and the filter config.
    /// </summary>
    private readonly EstimationOptions _estimationOptions;

    /// <summary>
    /// The alias map snapshot (ticket #83/#87: <c>aliases</c> — exact sensor keys mapped
    /// 1:1 to formula parts), read once at construction — same no-hot-reload posture.
    /// Empty = no aliases configured (every part resolves <see cref="SensorAliasPartState.Unmapped"/>).
    /// </summary>
    private readonly IReadOnlyDictionary<string, string> _aliases;

    /// <summary>
    /// The publish-defaults snapshot (ticket #88: <c>publish</c> — which sensor kinds
    /// reach the table, the debug lines, the publisher and the discovery configs), read
    /// once at construction — same no-hot-reload posture. Defaults to the built-in
    /// publish defaults when not provided (the test seam): {aliased hardware} ∪
    /// {calculated}; raw unaliased hardware sensors are off.
    /// </summary>
    private readonly PublishOptions _publishOptions;

    // Ticket #6: filter diagnostic condition keys already reported this run (the
    // once-per-condition-key logging policy — see LogFilterDiagnostics). Only the
    // sampling loop thread touches these; the lock mirrors the collectors'
    // DebugOnceLogger posture (defensive, cheap).
    private readonly HashSet<string> _loggedFilterDiagnostics = new(StringComparer.Ordinal);
    private readonly Lock _filterDiagnosticGate = new();

    // Ticket #87: estimation condition keys already reported this run — the same
    // once-per-condition-key policy as above, for the STATIC config conditions of
    // the formula wire-up (invalid fixed-watt entries, a topic-key collision with
    // the overall key): the config is a construction-time snapshot, so each
    // condition is either permanently present or permanently absent for the run —
    // once per run is the right visibility (the recurring RUNTIME conditions —
    // unresolved parts, a non-finite result — get the #19 gate below instead).
    private readonly HashSet<string> _loggedEstimationDiagnostics = new(StringComparer.Ordinal);
    private readonly Lock _estimationDiagnosticGate = new();

    // Ticket #87: the #19 gate for the formula engine's UNRESOLVED-PART warnings —
    // one condition per unresolved part (part + state + the configured key + #116's
    // required/optional flag): a part that resolves stops being a condition
    // (forgotten — a later absence re-surfaces fresh); a changed condition (e.g. a
    // different mapped key) warns on its own. The advice is distinguished by the
    // state — Unmapped → "add an alias", MappedAbsent → "check hardware/config"
    // (ticket #87, #53 discipline) — and by #116's gating: a REQUIRED part (cpu_power)
    // unresolved blocks the overall ("NOT published"), an unresolved OPTIONAL part
    // is excluded from the sum ("computed WITHOUT it"). The flag is deterministic
    // per part (required/optional is fixed in code), so it never splits a condition.
    private readonly RepeatWarningGate<(string Part, SensorAliasPartState State, string? MappedKey, bool Excluded)> _unresolvedPartWarnings = new();

    // Ticket #87: the #19 gate for the non-finite-result condition (obligation of
    // the #86 review): the engine can return a non-finite overall (a non-finite
    // sensor value passed through as given, or overflow), which must NEVER reach
    // the state payload — the sensor is suppressed for the cycle and the warning
    // re-surfaces with the #19 backoff while the anomaly persists (a recurring
    // runtime condition, not a static config one).
    private readonly RepeatWarningGate<string> _nonFiniteResultWarnings = new();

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
    /// Ticket #87: the key of the calculated overall sensor — <c>calculated.system.overall</c>,
    /// built through the production grammar (<see cref="SensorKeys.BuildCalculated"/>, the #84
    /// calculated contract), never a hand-typed literal. Fixed across runs — one overall
    /// entity per machine, never per cycle or per hardware layout. Replaces the retired
    /// <c>motherboard-0.estimated_total_power</c> (breaking, no migration — the key's
    /// component surface is the calculated grammar; the sensor's COMPONENT group stays
    /// Motherboard, the established home of system-wide derived readings — the payload's
    /// component surface is unchanged; #88 processed the taxonomy exposure without
    /// reshaping it).
    /// </summary>
    internal static readonly string OverallSensorKey = SensorKeys.BuildCalculated("system", "overall");

    /// <summary>
    /// Ticket #87: the display name of the calculated overall sensor (HA entity name,
    /// stdout table, MQTT payload) — fixed, human-readable, and free of the dedup rule
    /// D1's "cpu"/"core"/"package" keywords (the same choice the #84 calculated test
    /// feed documents). The sensor is injected post-filter, so D1 never applies to it
    /// anyway — the name stays marker-free by convention.
    /// </summary>
    internal const string OverallSensorName = "System Overall Power";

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
    /// (read once — no hot reload; a restart applies changes); the filter, estimation,
    /// alias and publish configs from the same snapshot.
    /// </summary>
    public SamplingWorker(
        IEnumerable<ISensorCollector> collectors,
        IOptions<AppOptions> options,
        ILogger<SamplingWorker> logger,
        ISensorPublisher? publisher = null)
        : this(collectors, GetSamplingPeriod(options), logger, publisher, options.Value.Collector, options.Value.Estimation, options.Value.Aliases, options.Value.Publish)
    {
    }

    /// <summary>
    /// Test seam: explicit sampling period instead of the configured one (tests run with
    /// sub-second periods; config validation keeps production intervals ≥ 1 s). The filter
    /// config defaults to the built-in defaults (pass-through) when not provided. The
    /// ESTIMATION config defaults to DISABLED when not provided — the formula engine
    /// (ticket #87) then yields no overall and no part decisions, which is what the
    /// existing wiring tests pin; production always passes the config section via the DI
    /// constructor (tests that exercise the formula pass <see cref="EstimationOptions"/>
    /// explicitly). The ALIAS map defaults to empty (every part unmapped) when not
    /// provided. The PUBLISH config defaults to the BUILT-IN publish defaults when not
    /// provided (ticket #88): {aliased hardware} ∪ {calculated} — raw unaliased hardware
    /// sensors are OFF, so a seam test that wants every collected sensor visible passes
    /// <see cref="PublishOptions"/> with <c>Hardware = true</c> explicitly (production
    /// always passes the config section via the DI constructor).
    /// </summary>
    internal SamplingWorker(
        IEnumerable<ISensorCollector> collectors,
        TimeSpan samplingPeriod,
        ILogger<SamplingWorker> logger,
        ISensorPublisher? publisher = null,
        CollectorOptions? collectorOptions = null,
        EstimationOptions? estimationOptions = null,
        IReadOnlyDictionary<string, string>? aliases = null,
        PublishOptions? publishOptions = null)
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
        _aliases = aliases ?? new Dictionary<string, string>(StringComparer.Ordinal);
        _publishOptions = publishOptions ?? new PublishOptions();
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
    /// formula engine (tickets #86/#87/#116 — the cycle's publishable set feeds alias resolution
    /// + the fixed formula; the overall joins the set as a regular sensor once the
    /// mandatory cpu_power part resolves — unresolved optional parts are excluded
    /// from the sum and warn-once, the rest of the conditions follow their
    /// established postures), then log the cycle table at Information
    /// and per-sensor detail at Debug. Everything downstream of the merge sees the
    /// filtered + calculated set.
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
        // collector readings — the derived overall sensor is not a reading and must
        // not mask a zero-filled motherboard group) per component group and releases one
        // warning per episode through the #19 gate. WARN-ONLY: the sensor set is never
        // touched — the readings keep publishing (the formula keeps consuming them).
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

        // Ticket #87: the formula engine wire-up. The engine consumes BOTH inputs from
        // ONE cycle's set (its value-source contract): the resolver's published keys and
        // the engine's value source are the SAME set — the PUBLISHABLE set (the filtered
        // set minus the raw duplicate keys; two collectors claiming one key is a
        // registration bug warned about above — the formula must not feed on what the
        // publisher drops). Both calls are pure; this worker owns the logging policy
        // (the gates + the once-per-run conditions below).
        var publishableSensors = ForPublishing(filteredSensors, outcome.DuplicateKeys);
        var resolutions = SensorAliasResolver.Resolve(
            _aliases,
            publishableSensors.Select(sensor => sensor.Key).ToList());
        var formula = FormulaEngine.Evaluate(resolutions, publishableSensors, _estimationOptions);

        // Unresolved parts → the advice variants through the #19 gate (warn-once per
        // part condition, re-reported with the suppressed count after the backoff; a part
        // that resolves stops being a condition and is forgotten — a later absence
        // re-surfaces fresh). #116: the consequence named in the advice follows the
        // gating — a REQUIRED part (cpu_power) unresolved → the overall is NOT
        // published; an OPTIONAL part unresolved → the overall is computed WITHOUT it
        // (excluded from the sum). Disabled estimation yields EMPTY decisions — a
        // decision, not a condition to warn about (#7's switch posture), so the gate
        // sees nothing.
        WarnUnresolvedParts(formula.Decisions);

        // Invalid fixed-watt entries (the loader filters fixed watts by KEYS only — the
        // VALUES pass through, so the condition is production-reachable): the engine
        // contributes 0 W for them silently (no diagnostic channel — #86's output spec),
        // so the WIRING surfaces them (obligation of the #86 review), mirroring the
        // retired estimator's warning + 0 W posture. A static config condition → once
        // per run, the same posture as the filter diagnostics.
        WarnInvalidFixedWatts();

        // The overall sensor joins the cycle's set as a REGULAR sensor when the formula
        // produced a finite value — the table, the debug lines and the publisher hand-off
        // below all see it like any other sensor (no further wiring: unit W / HA device
        // class power / state class measurement derive from its Power type; the kind is
        // Calculated — exposed across logs/payload/HA by #88; the publish defaults gate
        // it like any other sensor, via publish.calculated).
        //
        // Failure posture (#53 discipline — no zero-fill, no fabrication):
        //   • a REQUIRED part unresolved (#116 — OverallWatts null) → publish NOTHING
        //     (the warnings above are the user-facing signal); an unresolved OPTIONAL
        //     part never lands here — it is excluded from the measured sum and the
        //     overall publishes without it;
        //   • non-finite result → suppress the sensor for this cycle + warn (the #19
        //     gate; non-finite values must never reach the state payload — the serializer
        //     rejects them; obligation of the #86 review: the engine can produce +∞ via a
        //     non-finite input reading or an overflow, and the wiring cannot assume the
        //     result is guarded);
        //   • a sensor already carrying the overall key (reachable via a topic_key
        //     override, or a collector bug) → the explicit user intent wins (the
        //     established posture): warn once per run + skip the injection (no duplicate
        //     topic/entity).
        IReadOnlyList<SensorSample> sensors;
        if (formula.OverallWatts is double overallWatts)
        {
            if (!double.IsFinite(overallWatts))
            {
                WarnNonFiniteResult(overallWatts);
                sensors = filteredSensors;
            }
            else if (publishableSensors.Any(sensor => string.Equals(sensor.Key, OverallSensorKey, StringComparison.Ordinal)))
            {
                LogEstimationConditionOnce(
                    "estimation:topic-key-collision",
                    $"A sensor already uses the overall key '{OverallSensorKey}' (e.g. via a sensor_filters " +
                    "topic_key override) — the overall estimate is NOT injected (it would duplicate an MQTT " +
                    "topic / Home Assistant entity); make the override's topic key unique to get the estimate back.");
                sensors = filteredSensors;
            }
            else
            {
                sensors = [.. filteredSensors, BuildOverallSensor(overallWatts)];
            }
        }
        else
        {
            // A required part unresolved (#116 — decisions carry the per-part reasons)
            // or disabled — publish nothing. Optional parts never block (excluded).
            sensors = filteredSensors;
        }

        // Ticket #88: the publish defaults — what reaches the stdout table, the per-sensor
        // debug lines and the publisher hand-off (and through it the state topics and the
        // HA discovery configs) is the PUBLISH set: {aliased hardware} ∪ {calculated} by
        // default; the raw unaliased hardware sensors are off unless publish.hardware:
        // true (the toggle governs the RAW sensors only — the aliased ones ride
        // publish.aliases, so no double-publish). The gate is purely DOWNSTREAM: the
        // filter diagnostics, the plausibility guard and the formula engine above all saw
        // the PRE-gate sets (the engine's input contract is unchanged — it consumes the
        // filtered-minus-duplicates set whether or not those sensors publish).
        sensors = PublishSelector.Select(sensors, _aliases, _publishOptions);

        // Ticket #4: hand this cycle's sensors to the publishing path (non-blocking; the
        // publisher buffers while the broker is unreachable). The duplicate-key guard applies
        // here too (carried over from the --list-sensors TODO): sensors whose key is claimed
        // by more than one collector are NOT published — the warning above is the
        // user-facing signal. The overall sensor's key is fixed and collision-checked above
        // against the PUBLISHABLE set, so it normally survives this guard — pathological
        // edge: TWO sources claiming `calculated.system.overall` in the RAW set (e.g. two
        // test feeds) put the key into duplicateKeys, which blinds the collision check (the
        // claimants are stripped from the publishable input) and makes this guard drop the
        // injected overall too. The outcome stays safe (no duplicate topic; the
        // duplicate-key warning above already fired; the stdout table still shows the
        // overall) — the calculated grammar is produced by CPT itself, so it needs a
        // registration bug to reach this.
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
            // The messages describe the FILTERED set; the overall sensor (ticket
            // #87) is appended only once the mandatory cpu_power part resolved
            // (#116) — which an EMPTY publishable set can never deliver — so an
            // empty filtered set means no overall either (the unresolved-part
            // warnings explain it).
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
                return; // no overall injected: the cycle's user-visible output ends here
            }
        }

        // Ticket #88: sensors survived filtering, but the publish defaults suppressed
        // every one of them (the raw-off default with nothing aliased/calculated in the
        // cycle — e.g. a fresh install without aliases). The #6 review N2 discipline
        // applies to the publish set like it applies to the filtered set: the log must
        // say WHY nothing publishes — an empty table without an explanation would be a
        // silent failure. (Reachable only when the filtered set is non-empty: an empty
        // filtered set returned above.)
        if (sensors.Count == 0)
        {
            _logger.LogInformation(
                "Cycle {Cycle}: nothing to publish ({Survived} sensor(s) survived filtering — all suppressed by the publish defaults).",
                cycle,
                filteredSensors.Count);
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
            // Ticket #88: the line also carries the sensor's KIND (the origin taxonomy —
            // hardware/calculated/estimated, lower-cased like the table's KIND column and
            // the payload's `kind` field): every published sensor's cycle log says how
            // its value came to be.
            _logger.LogDebug(
                "{Key} = {Value} {Unit} ({Component}, {Kind}) — {Name}",
                sensor.Key,
                SensorTableFormatter.FormatValue(sensor.Value),
                sensor.Unit,
                sensor.Component.ToKey(),
                sensor.Kind.ToString().ToLowerInvariant(),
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
    /// Ticket #87: logs ONE estimation condition the first time its condition key is seen
    /// this run (once-per-condition-key — the same posture as the filter diagnostics): the
    /// conditions fed here are STATIC config conditions (an invalid fixed-watt entry, a
    /// topic-key collision with the overall key), so each is either permanently present or
    /// permanently absent for the run and warns exactly once. The recurring RUNTIME
    /// conditions (unresolved parts, a non-finite result) go through the #19 gates instead
    /// (re-visibility with the suppressed count).
    /// </summary>
    private void LogEstimationConditionOnce(string conditionKey, string message)
    {
        bool firstOfRun;
        lock (_estimationDiagnosticGate)
        {
            firstOfRun = _loggedEstimationDiagnostics.Add(conditionKey);
        }

        if (!firstOfRun)
        {
            return;
        }

        // The message is a ready-to-log string built here (config values like fixed-watt
        // components and sensor keys are echoed — they are not secrets); the
        // single-placeholder template keeps any braces inside it from being reinterpreted
        // (same posture as the filter diagnostics).
        _logger.LogWarning("{Message}", message);
    }

    /// <summary>
    /// Ticket #87: the unresolved-part warnings through the #19 gate — one condition per
    /// unresolved part (part + state + the configured key + #116's required/optional
    /// flag), so a part that resolves stops being a condition (forgotten — a later
    /// absence re-surfaces fresh). The advice has TWO independent distinctions: the
    /// STATE carries #87's non-negotiable #53 distinction — UNMAPPED → "no sensor mapped
    /// to part X (add an alias)" vs MAPPED-ABSENT → "mapped key Y is absent on this
    /// machine (check hardware/config)" (the engine's <see cref="FormulaPartDecision"/>
    /// carries exactly it) — and #116's gating carries the CONSEQUENCE: a REQUIRED part
    /// (cpu_power) unresolved BLOCKS the overall ("until the part resolves, the overall
    /// estimate ... is NOT published"), an unresolved OPTIONAL part is EXCLUDED from the
    /// measured sum ("the overall estimate ... is computed WITHOUT the part — it
    /// contributes 0 W"; add an alias to include it). First occurrence logs
    /// immediately; identical repeats are suppressed and re-reported with the count after
    /// the #19 backoff (the gate's established treatment of recurring runtime conditions).
    /// </summary>
    private void WarnUnresolvedParts(IReadOnlyList<FormulaPartDecision> decisions)
    {
        var conditions = decisions
            .Where(decision => decision.State != SensorAliasPartState.MappedPresent)
            .Select(decision => (decision.Part, decision.State, decision.MappedKey, decision.Excluded))
            .ToList();

        foreach (var due in _unresolvedPartWarnings.Process(conditions))
        {
            var (part, state, mappedKey, excluded) = due.Key;
            var consequence = excluded
                ? $"the overall estimate ({OverallSensorKey}) is computed WITHOUT the part (it contributes 0 W)"
                : $"until the part resolves, the overall estimate ({OverallSensorKey}) is NOT published";
            var advice = state switch
            {
                SensorAliasPartState.Unmapped => excluded
                    ? $"No sensor is mapped to formula part '{part}' (add an alias — config section 'aliases', " +
                      $"e.g. '<sensor-key>: {part}'); {consequence}."
                    : $"No sensor is mapped to formula part '{part}' — the MANDATORY formula part (#116); add an " +
                      $"alias (config section 'aliases', e.g. '<sensor-key>: {part}'); {consequence}.",
                SensorAliasPartState.MappedAbsent => excluded
                    ? $"Mapped sensor key '{mappedKey}' for formula part '{part}' is absent on this machine " +
                      "(check the hardware — is the sensor expected? — or the config — is the alias key " +
                      $"correct?); {consequence}."
                    : $"Mapped sensor key '{mappedKey}' for formula part '{part}' — the MANDATORY formula part " +
                      "(#116) — is absent on this machine (check the hardware — is the sensor expected? — or the " +
                      $"config — is the alias key correct?); {consequence}.",
                _ => state.ToString(),
            };

            var message = due.SuppressedRepeats == 0
                ? advice
                : advice + $" (repeated {due.SuppressedRepeats} times)";
            _logger.LogWarning("{Message}", message);
        }
    }

    /// <summary>
    /// Ticket #87 (obligation of the #86 review): surfaces INVALID FIXED-WATT entries —
    /// the loader filters the <c>estimation.fixed_watts</c> map by KEYS only (unknown
    /// components are dropped with a warning), the VALUES pass through untouched, so an
    /// invalid value is production-reachable. The engine contributes 0 W for them silently
    /// (no diagnostic channel — #86's output spec is the value + the part decisions), so
    /// the WIRING warns (mirroring the retired estimator's posture: warn + the component
    /// contributes 0 W). The map is a construction-time snapshot — the condition is
    /// checked every cycle but logged once per run (<see cref="LogEstimationConditionOnce"/>).
    /// </summary>
    private void WarnInvalidFixedWatts()
    {
        if (!_estimationOptions.Enabled || _estimationOptions.FixedWatts is null)
        {
            return; // disabled = a decision, not a condition (#7's switch posture)
        }

        foreach (var (component, watts) in _estimationOptions.FixedWatts)
        {
            if (!double.IsFinite(watts) || watts < 0)
            {
                LogEstimationConditionOnce(
                    "estimation:invalid-fixed-watts:" + component,
                    $"estimation.fixed_watts.{component} '{watts.ToString(CultureInfo.InvariantCulture)}' is " +
                    "invalid (must be a finite number >= 0) — ignored; the component contributes 0 W to " +
                    "the overall estimate.");
            }
        }
    }

    /// <summary>
    /// Ticket #87 (obligation of the #86 review): the non-finite-result posture. The engine
    /// returns <c>measuredWatts / efficiency + fixedWatts</c> with no result-finiteness
    /// check — it CAN produce +∞ two ways (a non-finite sensor value passed through as
    /// given; overflow — an absurd measured sum through a tiny efficiency), and the wiring
    /// cannot assume the result is guarded. The retired estimator's posture applies: a
    /// non-finite value must NEVER reach the state payload (the serializer rejects them),
    /// so the sensor is suppressed for this cycle and the warning goes through the #19
    /// gate (a recurring runtime condition — re-reported with the suppressed count after
    /// the backoff while the anomaly persists).
    /// </summary>
    private void WarnNonFiniteResult(double overallWatts)
    {
        foreach (var due in _nonFiniteResultWarnings.Process(["estimation:non-finite-result"]))
        {
            var message =
                $"The overall estimate is not finite ({overallWatts.ToString(CultureInfo.InvariantCulture)}) — " +
                $"the overall sensor ({OverallSensorKey}) is NOT published this cycle (non-finite values must " +
                "never reach the state payload). A non-finite sensor reading passed through the formula, or " +
                "an overflow (an absurd measured sum through the VRM efficiency), is the likely cause.";
            if (due.SuppressedRepeats > 0)
            {
                message += $" (repeated {due.SuppressedRepeats} times)";
            }

            _logger.LogWarning("{Message}", message);
        }
    }

    /// <summary>
    /// Ticket #87: builds the calculated overall sensor from the engine's result — the #84
    /// calculated contract (key grammar, topics, discovery identity) with the established
    /// fixture choices documented at <see cref="OverallSensorKey"/> /
    /// <see cref="OverallSensorName"/>. The kind is <see cref="SensorKind.Calculated"/>
    /// (the formula engine's output; exposed across logs/payload/HA by #88).
    /// </summary>
    private static SensorSample BuildOverallSensor(double overallWatts) => new()
    {
        Key = OverallSensorKey,
        Component = ComponentGroup.Motherboard, // see OverallSensorKey's remarks — the payload's component surface is unchanged (#88 processed; the overall keeps Motherboard)
        Type = SensorType.Power,
        Kind = SensorKind.Calculated,
        Value = overallWatts,
        Name = OverallSensorName,
    };

    /// <summary>
    /// Ticket #4 duplicate-key guard for the publishing path: sensors whose key is claimed
    /// by more than one collector are dropped (same guard as <c>--list-sensors</c> via
    /// <see cref="SensorSampler.FindDuplicateKeys"/> — duplicate keys would produce duplicate
    /// MQTT topics and Home Assistant entities). The cycle warning above stays the
    /// user-facing signal; publishing simply skips the ambiguous keys. Ticket #6: the guard
    /// runs on the FILTERED set (the duplicate keys are still computed from the raw set —
    /// a registration bug is a registration bug, filters or not). Ticket #87: the guard
    /// doubles as the formula INPUT filter — the engine must not feed on what the publisher
    /// drops.
    /// </summary>
    private static IReadOnlyList<SensorSample> ForPublishing(
        IReadOnlyList<SensorSample> sensors,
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
