using Cpt.Core.Sensors;
using Cpt.Host;

namespace Cpt.Tests.Sampling;

/// <summary>
/// Ticket #78 (F2a): the plausibility guard's deterministic unit pins — the guard is a
/// small dedicated component owned by the sampling loop (the collectors stay stateless
/// per cycle), so the K-cycle state is exercised synchronously here, without timers:
/// <list type="bullet">
/// <item><description>K boundary: 2 all-zero cycles → no warning, 3 → exactly one
/// (the #53 grounding data makes the strict all-zero check safe on real data — genuine
/// idle is distinctly non-zero and varying, 0.85 W observed).</description></item>
/// <item><description>Strictness: 0.001 W is a NON-zero reading — it neither counts
/// toward K nor is tolerated as zero; it resets the streak (#56's strict-zero
/// discipline).</description></item>
/// <item><description>Missing ≠ 0.0: a group with no published sensors produces no
/// evidence — it neither counts nor resets (null-valued readings never reach the
/// guard at all: the collectors skip them, pinned in the collector tests).</description></item>
/// <item><description>Per-group independence: a zero cpu group does not touch the gpu
/// counter (and a non-zero gpu reading does not reset the cpu streak).</description></item>
/// <item><description>Incomplete collections (#42): fully transparent — no count
/// changes, no gate bookkeeping (no evidence, no state change).</description></item>
/// <item><description>Gate semantics (#19): one warning per episode (first occurrence
/// at K, repeats suppressed, backoff re-report with the suppressed count), a non-zero
/// cycle resets the counter AND the gate (a fresh episode warns fresh).</description></item>
/// </list>
/// The loop-level wiring (the warning reaching the log, warn-only publishing, the LHM
/// zero-fill chain) is pinned in <see cref="SamplingWorkerPlausibilityGuardTests"/>.
/// </summary>
public class PowerPlausibilityGuardTests
{
    private const int K = PowerPlausibilityGuard.ConsecutiveZeroCycles;

    // Sensor shapes from the #53 machine session (real readings, elevated run):
    // package 35.35 W, GPU 108.39 W — genuine idle is distinctly non-zero.
    private static HardwareSensor CpuZero(string role = "cpu_package_power") =>
        SamplingTestDoubles.Sensor($"cpu-0.{role}", ComponentGroup.Cpu, SensorType.Power, 0.0);

    private static HardwareSensor CpuReal() =>
        SamplingTestDoubles.Sensor("cpu-0.cpu_package_power", ComponentGroup.Cpu, SensorType.Power, 35.35);

    private static HardwareSensor GpuZero(string role = "gpu_package") =>
        SamplingTestDoubles.Sensor($"gpu-0.{role}", ComponentGroup.Gpu, SensorType.Power, 0.0);

    private static HardwareSensor GpuReal() =>
        SamplingTestDoubles.Sensor("gpu-0.gpu_package", ComponentGroup.Gpu, SensorType.Power, 108.39);

    /// <summary>The #53 fabricated state: the cpu group's package + per-core SMU sensors, all 0.0 W.</summary>
    private static IReadOnlyList<HardwareSensor> FabricatedZeroCpu(int sensorCount = 9) =>
        [.. Enumerable.Range(0, sensorCount).Select(index => CpuZero(index == 0 ? "cpu_package_power" : $"core_{index}_smu"))];

    [Fact]
    public void Evaluate_AllZeroGroup_WarnsExactlyAtTheThirdCycle()
    {
        // K is pinned by the ticket (#53 grounding: strict all-zero can never fire on
        // real data — genuine idle observed down to 0.85 W, distinctly non-zero).
        Assert.Equal(3, K);

        var guard = new PowerPlausibilityGuard();
        IReadOnlyList<HardwareSensor> cycle = FabricatedZeroCpu();

        Assert.Empty(guard.Evaluate(cycle, collectionComplete: true)); // cycle 1 — count 1
        Assert.Empty(guard.Evaluate(cycle, collectionComplete: true)); // cycle 2 — count 2 (K-1): no warn
        var due = guard.Evaluate(cycle, collectionComplete: true);     // cycle 3 — count 3 (K): warn

        var warning = Assert.Single(due);
        Assert.Equal(ComponentGroup.Cpu, warning.Group);
        Assert.Equal(0, warning.SuppressedRepeats); // first occurrence: plain warning
        Assert.Equal(9, warning.SensorCount);
        Assert.Equal(K, warning.ZeroCycleCount);
    }

    [Fact]
    public void Evaluate_NearZeroReading_DoesNotTrigger()
    {
        // Strict zero (#56 discipline — no near-zero tolerance): 0.001 W is a NON-zero
        // reading. It disproves the all-zero hypothesis (resets the streak) — it must
        // never be tolerated as zero.
        var guard = new PowerPlausibilityGuard();
        IReadOnlyList<HardwareSensor> nearZero =
            [SamplingTestDoubles.Sensor("cpu-0.cpu_package_power", ComponentGroup.Cpu, SensorType.Power, 0.001)];

        Assert.Empty(guard.Evaluate(FabricatedZeroCpu(2), collectionComplete: true)); // count 1
        Assert.Empty(guard.Evaluate(FabricatedZeroCpu(2), collectionComplete: true)); // count 2
        Assert.Empty(guard.Evaluate(nearZero, collectionComplete: true));             // non-zero: RESET
        Assert.Empty(guard.Evaluate(FabricatedZeroCpu(2), collectionComplete: true)); // count 1
        Assert.Empty(guard.Evaluate(FabricatedZeroCpu(2), collectionComplete: true)); // count 2 — no warn
        Assert.Single(guard.Evaluate(FabricatedZeroCpu(2), collectionComplete: true)); // count 3 — warn
    }

    [Fact]
    public void Evaluate_PartiallyZeroGroup_NoWarning()
    {
        // ALL published sensors of the group must read exactly 0.0 — one non-zero
        // sensor (however small) keeps the group plausible.
        var guard = new PowerPlausibilityGuard();
        for (var cycle = 0; cycle < 5; cycle++)
        {
            IReadOnlyList<HardwareSensor> mixed = [CpuZero(), CpuReal()];
            Assert.Empty(guard.Evaluate(mixed, collectionComplete: true));
        }
    }

    [Fact]
    public void Evaluate_AbsentGroup_IsNeverEvidence()
    {
        // Missing ≠ 0.0: a group with no published sensors produces NO evidence — it
        // neither counts toward K nor resets an existing streak, and a group that is
        // absent for the whole run never warns.
        var guard = new PowerPlausibilityGuard();
        IReadOnlyList<HardwareSensor> gpuOnly = [GpuReal()];
        for (var cycle = 0; cycle < 5; cycle++)
        {
            Assert.Empty(guard.Evaluate(gpuOnly, collectionComplete: true)); // cpu absent — no evidence, ever
        }

        // The absence is transparent for the streak too: zero, absent, zero, zero warns
        // on the THIRD all-zero evidence cycle (the fourth call).
        Assert.Empty(guard.Evaluate([CpuZero()], collectionComplete: true)); // cpu count 1
        Assert.Empty(guard.Evaluate(gpuOnly, collectionComplete: true));     // cpu absent — transparent
        Assert.Empty(guard.Evaluate([CpuZero()], collectionComplete: true)); // cpu count 2
        Assert.Single(guard.Evaluate([CpuZero()], collectionComplete: true)); // cpu count 3 — warn
    }

    [Fact]
    public void Evaluate_PerGroupIndependence_NonZeroGroupDoesNotResetOther()
    {
        // A zero cpu group does not advance the gpu counter; a non-zero gpu reading
        // does not reset the cpu streak — per-group independent state.
        var guard = new PowerPlausibilityGuard();

        Assert.Empty(guard.Evaluate([CpuZero(), GpuZero()], collectionComplete: true)); // cpu 1, gpu 1
        Assert.Empty(guard.Evaluate([CpuZero(), GpuReal()], collectionComplete: true)); // cpu 2, gpu RESET
        var due = guard.Evaluate([CpuZero(), GpuZero()], collectionComplete: true);     // cpu 3 — warn; gpu 1

        var warning = Assert.Single(due); // only the cpu group warned — the gpu counter stayed behind
        Assert.Equal(ComponentGroup.Cpu, warning.Group);
        Assert.Equal(K, warning.ZeroCycleCount); // the cpu streak survived the gpu's non-zero cycle
    }

    [Fact]
    public void Evaluate_BothGroupsZero_IndependentWarnings()
    {
        // Two independently zero-filled groups produce two independent episode warnings
        // (one per group — the gate keys on the component group).
        var guard = new PowerPlausibilityGuard();
        IReadOnlyList<HardwareSensor> allZero = [CpuZero(), GpuZero()];

        Assert.Empty(guard.Evaluate(allZero, collectionComplete: true));
        Assert.Empty(guard.Evaluate(allZero, collectionComplete: true));
        var due = guard.Evaluate(allZero, collectionComplete: true);

        Assert.Equal(2, due.Count);
        Assert.Contains(due, warning => warning.Group == ComponentGroup.Cpu);
        Assert.Contains(due, warning => warning.Group == ComponentGroup.Gpu);
        Assert.All(due, warning => Assert.Equal(0, warning.SuppressedRepeats));
    }

    [Fact]
    public void Evaluate_NonZeroCycle_ResetsCounterAndGate()
    {
        // A non-zero reading ends the episode: the counter AND the gate reset — the
        // next episode's first warning is fresh (no carried backoff state).
        var guard = new PowerPlausibilityGuard();
        Assert.Empty(guard.Evaluate([CpuZero()], collectionComplete: true)); // count 1
        Assert.Empty(guard.Evaluate([CpuZero()], collectionComplete: true)); // count 2
        Assert.Single(guard.Evaluate([CpuZero()], collectionComplete: true)); // count 3 (K) — warn

        Assert.Empty(guard.Evaluate([CpuReal()], collectionComplete: true)); // episode ends — reset

        Assert.Empty(guard.Evaluate([CpuZero()], collectionComplete: true)); // count 1 — no warn
        Assert.Empty(guard.Evaluate([CpuZero()], collectionComplete: true)); // count 2 — no warn
        var fresh = Assert.Single(guard.Evaluate([CpuZero()], collectionComplete: true)); // count 3 — warn
        Assert.Equal(0, fresh.SuppressedRepeats); // FRESH first occurrence (the gate forgot the old episode)
    }

    [Fact]
    public void Evaluate_IncompleteCycle_NeitherCountsNorResets()
    {
        // #42 completeness semantics at the guard level: a cycle in which a collector
        // failed is transparent — it does not count toward K (no warning on it) and
        // does not reset the streak (the count survives it).
        var guard = new PowerPlausibilityGuard();
        Assert.Empty(guard.Evaluate(FabricatedZeroCpu(), collectionComplete: true));  // count 1
        Assert.Empty(guard.Evaluate(FabricatedZeroCpu(), collectionComplete: true));  // count 2
        Assert.Empty(guard.Evaluate(FabricatedZeroCpu(), collectionComplete: false)); // incomplete — transparent
        Assert.Single(guard.Evaluate(FabricatedZeroCpu(), collectionComplete: true));  // count 3 — warn: not reset, not counted
    }

    [Fact]
    public void Evaluate_IncompleteCycles_DoNotAdvanceTheGate()
    {
        // The transparency extends to the gate's bookkeeping: while the collection is
        // incomplete the gate is not touched at all, so the #19 backoff re-report
        // cannot land during the degraded window.
        var guard = new PowerPlausibilityGuard();
        Assert.Empty(guard.Evaluate([CpuZero()], collectionComplete: true)); // count 1
        Assert.Empty(guard.Evaluate([CpuZero()], collectionComplete: true)); // count 2
        Assert.Single(guard.Evaluate([CpuZero()], collectionComplete: true)); // count 3 (K) — warn

        // Nine incomplete cycles: frozen — no evidence, no state change.
        for (var cycle = 0; cycle < 9; cycle++)
        {
            Assert.Empty(guard.Evaluate([CpuZero()], collectionComplete: false));
        }

        // The first COMPLETED all-zero cycle after the warn is the gate's first repeat
        // (suppressed) — the re-report would have been due had the incomplete cycles
        // advanced the gate (#19 schedule: first occurrence at cycle 3, re-report at 13).
        Assert.Empty(guard.Evaluate([CpuZero()], collectionComplete: true));
    }

    [Fact]
    public void Evaluate_PersistentEpisode_GateDedupsAndBackoffReReports()
    {
        // The #19 schedule for a condition first present at cycle K: the first warning
        // lands at cycle 3 (warn-once across cycles — cycles 4-12 add nothing), the
        // backoff re-report with the suppressed count lands at cycle 13.
        var guard = new PowerPlausibilityGuard();
        for (var cycle = 0; cycle < K - 1; cycle++)
        {
            Assert.Empty(guard.Evaluate([CpuZero()], collectionComplete: true));
        }

        Assert.Single(guard.Evaluate([CpuZero()], collectionComplete: true)); // cycle 3 — first warning

        for (var cycle = 0; cycle < 9; cycle++)
        {
            Assert.Empty(guard.Evaluate([CpuZero()], collectionComplete: true)); // cycles 4-12 — suppressed
        }

        var reReport = Assert.Single(guard.Evaluate([CpuZero()], collectionComplete: true)); // cycle 13 — due
        Assert.Equal(10, reReport.SuppressedRepeats);
        Assert.Equal(K, reReport.ZeroCycleCount - 10); // the streak kept counting (13) while the gate deduped
    }

    [Fact]
    public void Evaluate_ActiveEpisode_AbsentCycleIsTransparent()
    {
        // An ACTIVE episode persists across no-evidence gaps: the group vanishes for a
        // cycle (no sensors — e.g. its readings were skipped upstream), then returns
        // all-zero. No new warning (the episode never ended), no reset.
        var guard = new PowerPlausibilityGuard();
        for (var cycle = 0; cycle < K; cycle++)
        {
            guard.Evaluate([CpuZero()], collectionComplete: true); // warn on the K-th
        }

        Assert.Empty(guard.Evaluate([GpuReal()], collectionComplete: true)); // cpu absent — transparent
        Assert.Empty(guard.Evaluate([CpuZero()], collectionComplete: true)); // same episode — suppressed repeat
    }
}
