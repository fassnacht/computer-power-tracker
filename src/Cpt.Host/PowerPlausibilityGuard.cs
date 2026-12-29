using Cpt.Core.Sensors;

namespace Cpt.Host;

/// <summary>
/// Ticket #78 (F2a): the plausibility guard against the #53 zero-filled-read failure
/// class. LibreHardwareMonitor zero-fills failed reads (absent PawnIO ring0 driver, or
/// a driver device that denies the non-elevated token), so a power group can be
/// published as nine fabricated 0.0 W sensors — indistinguishable from genuine zeros
/// through the <see cref="HardwareSensor.Value"/> API (genuine idle is distinctly
/// non-zero and varying: 0.85 W observed on the #53 machine). The guard watches the
/// sampling loop's output per component group and, when ALL of a group's published
/// sensors read EXACTLY 0.0 W for <see cref="ConsecutiveZeroCycles"/> consecutive
/// completed collections, releases ONE warning per episode through the #19
/// <see cref="RepeatWarningGate{TKey}"/> (dedup/backoff/reset). WARN-ONLY v1: the
/// guard never touches the sensor set — the readings keep publishing (the formula
/// keeps consuming them; zeros undercount, a documented behavior).
/// <para>
/// <b>Location:</b> the host sampling-loop level — <see cref="SamplingWorker"/> owns an
/// instance. The collectors are deliberately stateless per cycle, so the K-cycle state
/// lives here, not in any collector.
/// </para>
/// <para>
/// <b>Input:</b> the cycle's FILTERED sensor set (the collector readings that survive
/// the filter pipeline — what the cycle says about each group). Two deliberate
/// exclusions: the derived overall sensor (ticket #87) is CPT-derived, not a reading —
/// counting it would make the guard's verdict depend on the estimation config and
/// could never fire for the motherboard group (the overall carries fixed watts);
/// readings that never reach the set (null-valued, skipped by the collector) are
/// invisible by design — the #56 "null/missing ≠ 0.0" discipline lives at the collector
/// seam, and a group whose sensors are ALL missing produces no evidence (below).
/// Duplicate-key sensors stay in the guard's view: a registration-bug collision does
/// not change that a reading is zero, and the duplicate-key warning already covers the
/// collision loudly.
/// </para>
/// <para>
/// <b>Per-group evidence rules</b> (per-group independence — a zero cpu group does not
/// touch the gpu counter):
/// <list type="bullet">
/// <item><description>All of the group's sensors read EXACTLY 0.0 (strict — no
/// near-zero tolerance; genuine idle can be small, 0.85 W observed): the group's
/// zero-cycle count advances.</description></item>
/// <item><description>ANY sensor reads non-zero: the episode ENDS — the count resets
/// to zero and the gate forgets the group's condition (a fresh episode warns fresh).</description></item>
/// <item><description>The group has no sensors this cycle (absent — hardware change,
/// toggle off, vanished sensors): NO evidence — the count neither advances nor resets
/// ("no evidence, no state change"); an active episode persists across such gaps.</description></item>
/// </list>
/// </para>
/// <para>
/// <b>Incomplete collections (#42 semantics):</b> a cycle in which any collector
/// failed is FULLY transparent — no group's count changes and the gate is not touched
/// at all (not even its repeat bookkeeping): no evidence, no state change. The noisy
/// failure mode is already covered by the #19 collector-failure warnings; this guard
/// targets the SILENT zero-fill mode, and a degraded cycle is not a trustworthy
/// observation window for any group.
/// </para>
/// <para>
/// <b>Episodes and the gate:</b> the gate's condition is "the group is in an
/// all-zero episode" (count ≥ <see cref="ConsecutiveZeroCycles"/>). The condition is
/// present (fed to <see cref="RepeatWarningGate{TKey}.Process"/>) for as long as the
/// episode state persists — including across no-evidence gaps — so the FIRST cycle
/// that reaches K logs immediately, identical repeats are suppressed and re-reported
/// with the #19 backoff, and a non-zero cycle (condition absent) is forgotten: the
/// next episode warns with a fresh state.
/// </para>
/// <para>
/// <b>Threading:</b> only the sampling loop thread calls <see cref="Evaluate"/> (cycles
/// run sequentially); the gate's lock mirrors the established defensive posture.
/// </para>
/// </summary>
internal sealed class PowerPlausibilityGuard
{
    /// <summary>
    /// K (ticket #78): consecutive completed all-zero evidence cycles before the
    /// guard warns. The #53 grounding data makes the strict all-zero check safe on
    /// real data (genuine idle is distinctly non-zero and varying — 0.85 W observed).
    /// </summary>
    public const int ConsecutiveZeroCycles = 3;

    // Per-group episode state. Only the sampling loop thread touches this; the gate's
    // lock covers the gate's own bookkeeping (the established defensive posture).
    private readonly Dictionary<ComponentGroup, GroupState> _states = new();

    // Ticket #19 infra: one warning per episode (dedup/backoff), keyed by component
    // group — the episode is the condition; a non-zero cycle drops the key and the
    // gate forgets it, so the next episode warns fresh.
    private readonly RepeatWarningGate<ComponentGroup> _episodeGate = new();

    /// <summary>
    /// Evaluates one sampling cycle's FILTERED sensor set against the guard.
    /// </summary>
    /// <param name="sensors">
    /// The cycle's filtered sensor set (collector readings — NOT including the
    /// derived overall sensor; see the class remarks).
    /// </param>
    /// <param name="collectionComplete">
    /// <c>false</c> when any collector failed this cycle (#42 semantics): the cycle is
    /// fully transparent — no count changes, no gate bookkeeping (no evidence, no
    /// state change).
    /// </param>
    /// <returns>
    /// The warnings due this cycle (first occurrences with <c>SuppressedRepeats == 0</c>
    /// and backoff re-reports with the suppressed count), in the gate's decision order.
    /// The caller (the sampling worker) logs them — the guard decides, the loop owns
    /// the log (the established posture).
    /// </returns>
    public IReadOnlyList<ZeroEpisodeWarning> Evaluate(IReadOnlyList<HardwareSensor> sensors, bool collectionComplete)
    {
        ArgumentNullException.ThrowIfNull(sensors);

        if (!collectionComplete)
        {
            // Incomplete collection (#42): transparent — no evidence, no state change.
            return [];
        }

        foreach (var group in ComponentGroupExtensions.All)
        {
            var groupSensors = sensors.Where(sensor => sensor.Component == group).ToList();
            if (groupSensors.Count == 0)
            {
                continue; // no sensors published for the group: no evidence — skip (neither count nor reset)
            }

            if (groupSensors.All(sensor => sensor.Value == 0.0))
            {
                // STRICT zero (#56 discipline — no near-zero tolerance): the episode advances.
                if (!_states.TryGetValue(group, out var state))
                {
                    state = new GroupState();
                    _states[group] = state;
                }

                state.ZeroCycleCount++;
                state.SensorCount = groupSensors.Count;
            }
            else
            {
                // A non-zero reading disproves the all-zero hypothesis: the episode
                // ends — the count resets and the gate forgets the group's condition.
                _states.Remove(group);
            }
        }

        var activeEpisodes = _states
            .Where(pair => pair.Value.ZeroCycleCount >= ConsecutiveZeroCycles)
            .Select(pair => pair.Key)
            .ToList();

        return
        [
            .. _episodeGate.Process(activeEpisodes).Select(decision => new ZeroEpisodeWarning(
                decision.Key,
                _states[decision.Key].SensorCount,
                _states[decision.Key].ZeroCycleCount,
                decision.SuppressedRepeats)),
        ];
    }

    /// <summary>One group's episode state: the consecutive all-zero evidence cycle count
    /// and the group's sensor count at the last all-zero evidence cycle (for the message).</summary>
    private sealed class GroupState
    {
        public int ZeroCycleCount;
        public int SensorCount;
    }
}

/// <summary>
/// One plausibility-guard warning due this cycle (ticket #78): the group in its
/// all-zero episode, the episode's evidence data for the message, and the gate's
/// repeat state (<c>0</c> = the episode's first occurrence; > 0 = a backoff re-report
/// with that many suppressed identical repeats).
/// </summary>
internal sealed record ZeroEpisodeWarning(ComponentGroup Group, int SensorCount, int ZeroCycleCount, int SuppressedRepeats);
