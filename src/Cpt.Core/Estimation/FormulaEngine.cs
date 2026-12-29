using System.Globalization;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;

namespace Cpt.Core.Estimation;

/// <summary>
/// The v0.6.0 formula engine (ticket #86): the FIXED formula in code — never in YAML —
/// computed over the resolved 1:1 alias parts (#83; resolution is #85's
/// <see cref="SensorAliasResolver"/>, consumed as-is, never re-implemented) plus the
/// <c>estimation:</c> config (VRM efficiency + fixed watts).
/// <para>
/// <b>Purity:</b> no MQTT, no config loading, no logging side effects, no I/O — the
/// engine takes the resolver's per-part outcomes, one cycle's sensor values and the
/// config POCO, and returns the estimate + its resolution outcomes as data
/// (<see cref="FormulaEngineResult"/>). Stateless and synchronous. Wiring — the
/// sampling/publish path, warn-once, retiring <see cref="PowerEstimator"/>'s
/// <c>motherboard-0.estimated_total_power</c> — is ticket #87; until then the engine
/// is deliberately unused (the dead-code window the ticket accepts: main stays green,
/// the math/decisions review stays separated from the contract noise).
/// </para>
/// <para>
/// <b>Formula (fixed in code):</b>
/// <c>overall = (cpu_power + gpu_power) / vrm_efficiency + Σ fixed_watts</c>
/// <list type="bullet">
/// <item><description><b>1:1 measured parts — no summing anywhere:</b> each part
/// (<see cref="SensorAliases.KnownParts"/>) contributes exactly the value of the ONE
/// sensor mapped to it, or nothing when unresolved. Under 1:1 the user owns the
/// mapping choice — the engine never sums multiple sensors into one part, and the
/// estimate is deliberately NOT value-identical to today's sum-all estimate (the
/// replacement is a deliberate breaking change, #87).</description></item>
/// <item><description><b>VRM efficiency — division, not multiplication:</b> the
/// measured parts pass through the efficiency (the sensors measure the power the
/// components receive AFTER the voltage-regulator losses, so the wall draw is the
/// component draw DIVIDED by the efficiency — the same loss model as
/// <see cref="PowerEstimator"/>). The fixed watts are NOT VRM-converted: they are
/// end-component estimates, added unadjusted (same treatment as today).</description></item>
/// <item><description><b>Efficiency guard:</b> <c>vrm_efficiency</c> must be a finite
/// number in (0, 1] — ≤ 0 is a config error (the formula never divides by zero) and
/// the valid domain mirrors <see cref="EstimationOptions.VrmEfficiency"/>'s DOCUMENTED
/// contract (> 0, ≤ 1); the loader's [Range] additionally enforces a 0.000001 floor,
/// so values in (0, 0.000001) pass this guard yet are rejected at config load.
/// The config loader rejects invalid values at STARTUP (fatal validation),
/// so the guard only ever fires on direct construction (tests, embedding) — it fails
/// fast with an <see cref="ArgumentException"/> rather than inventing a neutral
/// number (#53 discipline: no fabricated values).</description></item>
/// </list>
/// </para>
/// <para>
/// <b>Unresolved handling — decisions, not behavior:</b> a part is unresolved when
/// (a) no key is mapped to it (<see cref="SensorAliasPartState.Unmapped"/>) or (b) its
/// mapped key is absent on this machine (<see cref="SensorAliasPartState.MappedAbsent"/>
/// — a config written for one machine can run on another; a runtime data condition,
/// deliberately NOT a config error). ANY unresolved part means NO overall value
/// (all-or-nothing: a partial formula would fabricate a total the inputs do not
/// support). The engine never zero-fills (#53: a fabricated 0 W is worse than
/// silence) and returns a <see cref="FormulaPartDecision"/> per part — the two
/// unresolved variants are distinguished exactly, so #87 can tell "no sensor mapped
/// to part X (add an alias)" from "mapped key Y is absent (check hardware/config)".
/// The engine decides and reports; turning decisions into warn-once + diagnose
/// behavior is #87 (the engine never warns).
/// </para>
/// <para>
/// <b>Value source contract:</b> for a <see cref="SensorAliasPartState.MappedPresent"/>
/// part the engine reads the value from <paramref name="sensors"/> by the mapped key —
/// the resolver's published keys and the engine's value source must be the SAME
/// sensor set (#87 derives both from one cycle's publishable set). A MappedPresent key
/// missing from the set is a wiring contract violation: <see cref="ArgumentException"/>
/// (fail fast on a wiring bug; unreachable in production). Since #45 every sensor is
/// power (<see cref="SensorType"/> is single-valued), so the parts' values are power
/// by construction — no type check. Values pass through as given: negative/non-finite
/// readings are a collector bug outside this class's scope (same posture as
/// <see cref="PowerEstimator"/>).
/// </para>
/// <para>
/// <b>Fixed watts:</b> the configured map is summed AS GIVEN (default merging for
/// missing components and unknown-key filtering are the loader's job — mirrors
/// <see cref="PowerEstimator"/>'s posture). An invalid entry (negative or non-finite —
/// watts cannot subtract from the estimate) contributes 0 W: <see cref="PowerEstimator"/>'s
/// numeric posture. The engine has NO diagnostic channel (ticket #86's output spec is
/// the value + the part decisions), so surfacing invalid fixed-watt entries is the
/// wiring's (#87) concern, not the engine's.
/// </para>
/// <para>
/// <b>Disabled estimate:</b> <see cref="EstimationOptions.Enabled"/> is honored here —
/// a disabled engine yields a <see langword="null"/> overall + EMPTY decisions (a
/// decision, not a condition to warn about — #7's single-source-of-truth switch
/// posture; empty decisions keep the wiring from warning about parts while the
/// engine is off).
/// </para>
/// <para>
/// <b>Precision/rounding:</b> full-precision <see cref="double"/>, never rounded
/// (rounding once at the display layer is the established posture: the MQTT payload
/// and Home Assistant carry the raw value and render it themselves). Double addition
/// is order-dependent in the last ULP: the parts sum in decision order
/// (<see cref="SensorAliases.KnownParts"/> via the resolver) and the fixed watts sum
/// in the config map's enumeration order — both deterministic per config (the same
/// posture <see cref="PowerEstimator"/> states); the deviation is irrelevant at the
/// display precision.
/// </para>
/// </summary>
public static class FormulaEngine
{
    /// <summary>
    /// Evaluates the fixed formula over one resolution (#85's output) and one cycle's
    /// sensor values. <paramref name="resolutions"/> always carries one row per known
    /// part (the resolver's contract); the engine echoes them 1:1 as decisions.
    /// </summary>
    /// <param name="resolutions">
    /// The per-part outcomes of <see cref="SensorAliasResolver.Resolve"/> (#85) —
    /// consumed as-is, never re-resolved (one resolution per cycle; the engine adds no
    /// resolution logic of its own). Not mutated; the decisions echo its order.
    /// </param>
    /// <param name="sensors">
    /// One cycle's sensor set — the SAME set the resolver ran against (see the value
    /// source contract in the class remarks). Only the mapped keys are read; the set
    /// is not mutated.
    /// </param>
    /// <param name="options">
    /// The <c>estimation</c> config section (enabled switch, VRM efficiency, fixed
    /// watts); treated as read-only.
    /// </param>
    /// <returns>
    /// The overall value (or <see langword="null"/> — unresolved or disabled) + the
    /// per-part decisions (see <see cref="FormulaEngineResult"/>).
    /// </returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="options"/>'s <c>VrmEfficiency</c> is not a finite number in
    /// (0, 1] (the efficiency guard — the formula never divides by zero), or a
    /// <see cref="SensorAliasPartState.MappedPresent"/> resolution names a key the
    /// sensor set does not contain (wiring contract violation).
    /// </exception>
    public static FormulaEngineResult Evaluate(
        IReadOnlyList<SensorAliasPartResolution> resolutions,
        IReadOnlyList<HardwareSensor> sensors,
        EstimationOptions options)
    {
        ArgumentNullException.ThrowIfNull(resolutions);
        ArgumentNullException.ThrowIfNull(sensors);
        ArgumentNullException.ThrowIfNull(options);

        if (!options.Enabled)
        {
            // Disabled: no overall, no decisions (a decision, not a condition —
            // #7's switch posture; empty decisions keep the wiring from warning
            // about parts while the engine is off).
            return new FormulaEngineResult(null, []);
        }

        var efficiency = RequireValidEfficiency(options.VrmEfficiency);

        var decisions = new List<FormulaPartDecision>(resolutions.Count);
        var measuredWatts = 0.0;
        var allResolved = true;

        foreach (var resolution in resolutions)
        {
            var decision = ResolvePart(resolution, sensors);
            decisions.Add(decision);

            if (decision.State == SensorAliasPartState.MappedPresent && decision.ValueWatts is double partWatts)
            {
                // 1:1: the part contributes exactly its ONE mapped sensor's value —
                // no summing across sensors. (ResolvePart sets the value for every
                // MappedPresent decision; the pattern match just reads it.)
                measuredWatts += partWatts;
            }
            else
            {
                allResolved = false;
            }
        }

        if (!allResolved)
        {
            // All-or-nothing: ANY unresolved part (no mapping OR mapped-but-absent)
            // means no overall value — never zero-filled, never fabricated (#53).
            // The decisions carry the distinction for #87's warnings.
            return new FormulaEngineResult(null, decisions);
        }

        // Every part resolved: (cpu_power + gpu_power) / efficiency + fixed watts.
        // The parts summed in decision order (KnownParts via the resolver —
        // deterministic); the fixed watts are NOT VRM-converted.
        var fixedWatts = SumFixedWatts(options.FixedWatts);
        return new FormulaEngineResult(measuredWatts / efficiency + fixedWatts, decisions);
    }

    /// <summary>
    /// Turns one resolution row into a decision: a MappedPresent part reads its ONE
    /// mapped sensor's value; an unresolved part (no mapping OR mapped-but-absent)
    /// carries the variant + the configured key (when there is one) and NO value —
    /// the engine never zero-fills (#53).
    /// </summary>
    private static FormulaPartDecision ResolvePart(
        SensorAliasPartResolution resolution,
        IReadOnlyList<HardwareSensor> sensors)
    {
        if (resolution.State != SensorAliasPartState.MappedPresent)
        {
            return new FormulaPartDecision(resolution.Part, resolution.State, resolution.MappedKey, null);
        }

        // MappedPresent: the resolver guaranteed the key is among the published set —
        // the same set the engine was handed (the value source contract), so the key
        // MUST be found. First match wins (list order) — deterministic even if a
        // duplicate-key registration bug ever let two sensors claim one key.
        var sensor = sensors.FirstOrDefault(candidate =>
            string.Equals(candidate.Key, resolution.MappedKey, StringComparison.Ordinal));

        if (sensor is null)
        {
            throw new ArgumentException(
                $"Resolution reports '{resolution.MappedKey}' as MappedPresent, but the sensor set does " +
                "not contain it — the resolver's published keys and the engine's value source must be the " +
                "same sensor set (one cycle's publishable set); this is a wiring contract violation.");
        }

        return new FormulaPartDecision(resolution.Part, resolution.State, resolution.MappedKey, sensor.Value);
    }

    /// <summary>
    /// The efficiency guard (ticket #86): <c>vrm_efficiency</c> must be a finite
    /// number in (0, 1] — ≤ 0 is a config error (never divides by zero). The domain
    /// mirrors the loader's DOCUMENTED contract (> 0, ≤ 1); its [Range] additionally
    /// enforces a 0.000001 floor (values in (0, 0.000001) are config-load errors).
    /// The loader rejects everything else
    /// at startup, so this guard only fires on direct construction — fail fast, never
    /// invent a neutral number (#53).
    /// </summary>
    private static double RequireValidEfficiency(double configured)
    {
        if (double.IsFinite(configured) && configured > 0 && configured <= 1)
        {
            return configured;
        }

        throw new ArgumentException(
            $"estimation.vrm_efficiency '{configured.ToString(CultureInfo.InvariantCulture)}' is not a " +
            "valid efficiency (must be a finite number > 0 and <= 1) — the formula never divides by zero " +
            "and never runs on a non-loss-model efficiency; the config loader rejects invalid values at " +
            "startup, so this guard covers direct construction.");
    }

    /// <summary>
    /// The fixed side of the sum: every entry of the configured map contributes its
    /// watts (the map is summed AS GIVEN — default merging is the loader's job,
    /// mirroring <see cref="PowerEstimator"/>'s posture). An invalid entry (negative
    /// or non-finite — watts cannot subtract from the estimate) contributes 0 W. A
    /// <see langword="null"/> map (only reachable via direct construction — the
    /// loader and the POCO initializer never produce one) contributes nothing. The
    /// engine has no diagnostic channel (ticket #86's output spec); surfacing invalid
    /// entries is the wiring's (#87) concern.
    /// </summary>
    private static double SumFixedWatts(Dictionary<string, double>? fixedWatts)
    {
        if (fixedWatts is null)
        {
            return 0;
        }

        var total = 0.0;
        foreach (var (_, watts) in fixedWatts)
        {
            if (!double.IsFinite(watts) || watts < 0)
            {
                continue;
            }

            total += watts;
        }

        return total;
    }
}
