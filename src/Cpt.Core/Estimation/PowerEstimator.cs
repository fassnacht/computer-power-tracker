using System.Globalization;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;

namespace Cpt.Core.Estimation;

/// <summary>
/// The overall power estimation (ticket #7): the pure core that turns one sampling
/// cycle's POST-FILTER sensor set plus the <c>estimation</c> config into the
/// <c>estimated_total_power</c> sensor. The host (SamplingWorker) injects the returned
/// sensor into the post-filter list as a REGULAR sensor — the existing MQTT publishing
/// and Home Assistant discovery machinery then handles it like any other sensor
/// (Power type → unit <c>W</c>, HA device class <c>power</c>, state class
/// <c>measurement</c>), so this class has no I/O, no logging and no dependencies
/// beyond the sensor model and the config POCO.
/// <para>
/// <b>Formula:</b>
/// <c>estimate = (Σ measured power sensors) / vrm_efficiency + Σ fixed_watts</c>
/// <list type="bullet">
/// <item><description><b>Measured sum:</b> only <see cref="SensorType.Power"/> sensors
/// from the input set are summed (the single reference to the type lives in
/// <see cref="SumMeasuredPower"/> — ticket #45 made the sensor model power-only
/// (<see cref="SensorType"/> is single-valued), so everything reaching the estimation
/// is power anyway; the filter is a no-op safety net). The input is the POST-FILTER set: the filter
/// pipeline's dedup rules (ticket #6) already removed sensors measuring the same
/// quantity, so "deduplicated sum" is the input's contract, not something the
/// estimator re-implements. Values are summed as given — negative readings are a
/// collector bug outside this class's scope (collectors skip unreadable/negative
/// readings per cycle by design) and the estimate neither clamps nor invents policy
/// around them.</description></item>
/// <item><description><b>VRM efficiency — division, not multiplication:</b> the
/// sensors measure the power the components receive AFTER the voltage-regulator
/// losses; the wall draw is the component draw DIVIDED by the efficiency (an
/// efficiency of 0.9 means ~11% of the delivered power is lost in the VRM, so the
/// wall draw is higher than the measured sum). The knob is specifically the VRM's
/// efficiency, so it adjusts the MEASURED path only — <see cref="EstimationOptions.FixedWatts"/>
/// estimates unmeasured component draws and is added afterwards, unadjusted
/// (the ticket's formula: "sum ... adjusted by vrm_efficiency, PLUS fixed_watts";
/// see also <see cref="EstimationOptions.VrmEfficiency"/>'s own contract).</description></item>
/// <item><description><b>Fixed watts:</b> every entry of the configured map is summed
/// (the config loader merges the built-in defaults for missing components and rejects
/// unknown keys; the estimator sums the map AS GIVEN — no default merging here).
/// A component set to 0 legitimately contributes nothing; a NEGATIVE or non-finite
/// value is invalid (watts cannot subtract from the estimate) — Warning diagnostic +
/// the component contributes 0 W.</description></item>
/// </list>
/// <para>
/// <b>Zero power sensors:</b> when the input holds no power sensor at all (e.g. a
/// machine without RAPL, or a filter that drops everything), the estimate is the
/// fixed-watts total alone PLUS a Warning diagnostic — the estimate stays meaningful
/// (the unmeasured components are real) and the log explains why no measured draw is
/// represented. The diagnostic is reported on EVERY call; the once-per-run dedup is
/// the host's job (the estimator stays stateless/pure, like the filter pipeline).
/// </para>
/// <para>
/// <b>Invalid-value posture (mirrors the filter pipeline's tolerance):</b> every
/// invalid input degrades to a Warning diagnostic + a sane fallback, never fatal —
/// an invalid <c>vrm_efficiency</c> (≤ 0, &gt; 1 or non-finite) skips the loss
/// adjustment (efficiency 1.0 — neutral: no invented losses, no division by zero);
/// invalid fixed-watt entries contribute 0 W; a non-FINITE result (overflow, e.g. an
/// absurd measured sum through a tiny efficiency) suppresses the sensor entirely
/// (non-finite values must never reach the state payload — the serializer rejects
/// them). Loader coverage differs per knob: an invalid <c>vrm_efficiency</c> is
/// rejected at STARTUP (fatal Range validation — the runtime efficiency guard then
/// only covers direct construction, where the loader never runs), but the loader
/// filters the fixed watts by KEYS only (unknown components are dropped with a
/// warning) — the VALUES pass through untouched, so the fixed-watt guard is
/// load-bearing in production, not dead code.
/// </para>
/// <para>
/// <b>Precision/rounding:</b> the estimate is a full-precision <see cref="double"/> —
/// the estimator never rounds (rounding once at the display layer is the established
/// posture: the stdout table/debug lines round to 2 decimals in
/// <c>SensorTableFormatter</c>; the MQTT payload and Home Assistant carry the raw
/// value and render it themselves). Double addition is order-dependent in the last
/// ULP — the sum runs in the config map's enumeration order, deterministic per
/// config; the deviation is irrelevant at the display precision.
/// </para>
/// <para>
/// <b>Key design (collision-free, scheme-compliant):</b>
/// <c>motherboard-0.estimated_total_power</c> via <see cref="SensorKeys.Build"/> —
/// NOT a free-form <c>system.*</c> key: every consumer of a sensor key requires the
/// <c>&lt;component&gt;-&lt;index&gt;.&lt;role&gt;</c> scheme (the table formatter,
/// the debug lines and the MQTT payload all call <c>Component.ToKey()</c>, which
/// throws for a group-less sensor), and <see cref="ComponentGroup"/> has no
/// "system" member. <see cref="ComponentGroup.Motherboard"/> is the board-level group
/// where system-wide readings conventionally live (hwmon board sensors); the fixed
/// role slug cannot collide with collector-generated keys (roles are sanitized
/// hardware labels), and the host checks the injection point for collisions anyway
/// (a user <c>topic_key</c> override resolving to this key wins — Warning + no
/// injection, the established "explicit user intent beats a default rule" posture).
/// </para>
/// </summary>
public static class PowerEstimator
{
    /// <summary>
    /// The fixed role slug of the estimation sensor (<c>estimated_total_power</c>) —
    /// the role segment of <see cref="EstimatedTotalPowerKey"/>.
    /// </summary>
    private const string EstimatedTotalPowerRole = "estimated_total_power";

    /// <summary>
    /// The stable, collision-free key of the estimation sensor:
    /// <c>motherboard-0.estimated_total_power</c> (built via <see cref="SensorKeys.Build"/>,
    /// so the scheme, MQTT-topic safety and HA discovery sanitization all apply
    /// unchanged). Fixed across runs — the estimate is one entity per machine, never
    /// per cycle or per hardware layout.
    /// </summary>
    public static readonly string EstimatedTotalPowerKey =
        SensorKeys.Build(ComponentGroup.Motherboard, 0, EstimatedTotalPowerRole);

    /// <summary>
    /// The display name of the estimation sensor (HA entity name, stdout table,
    /// MQTT payload) — fixed, human-readable, and free of the dedup rule D1's
    /// "cpu"/"core"/"package" keywords (the estimate is injected post-filter and is
    /// never subject to that rule anyway).
    /// </summary>
    public const string EstimatedTotalPowerName = "Estimated Total Power";

    /// <summary>
    /// Runs the estimation over one sampling cycle's sensor set.
    /// </summary>
    /// <param name="sensors">
    /// The POST-FILTER sensor set to sum (the filter pipeline's output, minus the raw
    /// duplicate keys the host excludes from the publishable set — see SamplingWorker);
    /// not mutated, non-power sensors are ignored by the sum. The host may pass the
    /// full set even when empty — zero power sensors is a handled posture, not an
    /// error.
    /// </param>
    /// <param name="options">
    /// The <c>estimation</c> config section (enabled switch, VRM efficiency, fixed
    /// watts); treated as read-only. <see cref="EstimationOptions.Enabled"/> is
    /// honored here (a disabled estimate yields an empty result — the single source
    /// of truth for the switch, no host-side pre-check needed).
    /// </param>
    /// <returns>The sensor to inject (or <see langword="null"/>) + diagnostics
    /// (see <see cref="EstimationResult"/>).</returns>
    public static EstimationResult Estimate(IReadOnlyList<HardwareSensor> sensors, EstimationOptions options)
    {
        ArgumentNullException.ThrowIfNull(sensors);
        ArgumentNullException.ThrowIfNull(options);

        var diagnostics = new List<EstimationDiagnostic>();

        if (!options.Enabled)
        {
            // Disabled: no sensor, no diagnostics (a disabled estimate is a decision,
            // not a condition to warn about — not even the zero-power one).
            return new EstimationResult(null, diagnostics);
        }

        // Collision guard: a sensor that already carries the estimation key (reachable
        // via a sensor_filters topic_key override, or a collector bug) would produce a
        // duplicate MQTT topic / HA entity. The explicit override wins (the established
        // posture — user intent beats a default rule): warn + skip the injection.
        if (sensors.Any(sensor => string.Equals(sensor.Key, EstimatedTotalPowerKey, StringComparison.Ordinal)))
        {
            diagnostics.Add(new EstimationDiagnostic(
                "estimation:topic-key-collision",
                $"A sensor already uses the estimation key '{EstimatedTotalPowerKey}' (e.g. via a " +
                "sensor_filters topic_key override) — the estimated_total_power sensor is NOT injected " +
                "(it would duplicate an MQTT topic / Home Assistant entity); make the override's topic " +
                "key unique to get the estimation back."));
            return new EstimationResult(null, diagnostics);
        }

        var efficiency = ResolveEfficiency(options.VrmEfficiency, diagnostics);
        var (measuredWatts, powerSensorCount) = SumMeasuredPower(sensors);
        var fixedWatts = SumFixedWatts(options.FixedWatts, diagnostics);

        if (powerSensorCount == 0)
        {
            // Ticket #7: no power sensors → fixed watts only + warning. Reported on
            // every call; the once-per-run dedup lives in the host (purity).
            diagnostics.Add(new EstimationDiagnostic(
                "estimation:no-power-sensors",
                $"No power sensors reached the estimation — the estimate is the fixed-watt total " +
                $"only ({FormatWatts(fixedWatts)} W). Measured draw is not represented; check the " +
                "collectors / collector.sensor_filters if power sensors are expected."));
        }

        var estimate = measuredWatts / efficiency + fixedWatts;
        if (!double.IsFinite(estimate))
        {
            // Overflow guard (e.g. an absurd measured sum through a tiny efficiency):
            // a non-finite value must never reach the state payload — suppress the
            // sensor for this cycle and tell the user why.
            diagnostics.Add(new EstimationDiagnostic(
                "estimation:non-finite-result",
                $"The estimated total power is not finite (measured {measuredWatts} W / efficiency " +
                $"{efficiency.ToString(CultureInfo.InvariantCulture)} + fixed " +
                $"{fixedWatts.ToString(CultureInfo.InvariantCulture)} W) — the estimated_total_power " +
                "sensor is NOT injected this cycle (non-finite values must never reach the state " +
                "payload)."));
            return new EstimationResult(null, diagnostics);
        }

        return new EstimationResult(
            new HardwareSensor
            {
                Key = EstimatedTotalPowerKey,
                Component = ComponentGroup.Motherboard,
                Type = SensorType.Power,
                Value = estimate,
                Name = EstimatedTotalPowerName,
            },
            diagnostics);
    }

    /// <summary>
    /// Resolves <c>estimation.vrm_efficiency</c>: any finite value in (0, 1] is honored
    /// as-is (1.0 = no losses, the neutral valid edge); everything else (≤ 0 — a zero
    /// would divide by zero — &gt; 1 — not a loss model, NaN/∞) is invalid: Warning +
    /// the NEUTRAL fallback 1.0 (the measured sum passes through unadjusted — the
    /// invalid-multiplier posture of the filter pipeline: "ignored; the value is left
    /// uncalibrated", never an invented number).
    /// </summary>
    private static double ResolveEfficiency(double configured, List<EstimationDiagnostic> diagnostics)
    {
        if (double.IsFinite(configured) && configured > 0 && configured <= 1)
        {
            return configured;
        }

        // Raw value echoed (the filter's invalid-multiplier message posture) — the
        // display-rounded FormatWatts would misrender e.g. 0.000001 as "0".
        diagnostics.Add(new EstimationDiagnostic(
            "estimation:invalid-vrm-efficiency",
            $"estimation.vrm_efficiency '{configured.ToString(CultureInfo.InvariantCulture)}' is not " +
            "a valid efficiency (must be > 0 and <= 1) — ignored; the measured sum is used " +
            "unadjusted (efficiency 1.0)."));
        return 1.0;
    }

    /// <summary>
    /// The measured side of the sum: every <see cref="SensorType.Power"/> sensor of the
    /// input contributes its value, everything else is ignored (the single reference to
    /// <see cref="SensorType"/> in the estimation — ticket #45 made the type
    /// single-valued, so this filter is a no-op safety net today; adapt HERE if the
    /// sensor model changes). Values are summed as given (negative readings are a
    /// collector bug outside this class's scope — see the class remarks).
    /// </summary>
    /// <param name="MeasuredWatts">The sum (0 when no power sensor is present).</param>
    /// <param name="PowerSensorCount">How many power sensors contributed (drives the
    /// zero-power-sensors diagnostic).</param>
    private static (double MeasuredWatts, int PowerSensorCount) SumMeasuredPower(IReadOnlyList<HardwareSensor> sensors)
    {
        var measuredWatts = 0.0;
        var powerSensorCount = 0;

        foreach (var sensor in sensors)
        {
            if (sensor.Type != SensorType.Power)
            {
                continue;
            }

            measuredWatts += sensor.Value;
            powerSensorCount++;
        }

        return (measuredWatts, powerSensorCount);
    }

    /// <summary>
    /// The fixed side of the sum: every entry of the configured map contributes its
    /// watts (the map is summed AS GIVEN — default merging is the loader's job). A
    /// negative or non-finite entry is invalid (watts cannot subtract from the
    /// estimate): Warning + the component contributes 0 W. A <see langword="null"/> map
    /// (only reachable via direct construction — the loader and the POCO initializer
    /// never produce one) contributes nothing.
    /// </summary>
    private static double SumFixedWatts(Dictionary<string, double>? fixedWatts, List<EstimationDiagnostic> diagnostics)
    {
        if (fixedWatts is null)
        {
            return 0;
        }

        var total = 0.0;
        foreach (var (component, watts) in fixedWatts)
        {
            if (!double.IsFinite(watts) || watts < 0)
            {
                diagnostics.Add(new EstimationDiagnostic(
                    "estimation:invalid-fixed-watts:" + component,
                    $"estimation.fixed_watts.{component} '{watts.ToString(CultureInfo.InvariantCulture)}' " +
                    "is invalid (must be a finite number >= 0) — ignored; the component contributes " +
                    "0 W to the estimate."));
                continue;
            }

            total += watts;
        }

        return total;
    }

    /// <summary>
    /// Renders a watt/efficiency number for a diagnostic message: invariant culture,
    /// 2 decimals with trailing zeros trimmed — the same display posture as the stdout
    /// table (<c>SensorTableFormatter.FormatValue</c>; duplicated here because the
    /// estimator must not depend on the host layer).
    /// </summary>
    private static string FormatWatts(double value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture);
}