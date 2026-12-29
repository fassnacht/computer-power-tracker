using Cpt.Core.Configuration;
using Cpt.Core.Estimation;
using Cpt.Core.Sensors;

namespace Cpt.Tests.Estimation;

/// <summary>
/// The formula engine (ticket #86): the FIXED formula in code over the resolved 1:1
/// alias parts (#83/#85) + the estimation config — pure computation, no I/O. Pins:
/// the worked example (to the cent), the efficiency guard (≤ 0 → error, never divide
/// by zero), the #116 cpu gating (the MANDATORY cpu_power unresolved — no-mapping OR
/// mapped-but-absent → no overall; an unresolved OPTIONAL part → excluded from the
/// measured sum, the overall publishes WITHOUT it), both unresolved variants
/// distinguished (no-mapping vs mapped-but-absent, never zero-filled), fixed watts
/// NOT VRM-converted, the disabled posture and the precision posture (no rounding
/// inside the engine). The engine is fed the REAL
/// resolver's output (#85 consumed as-is — no re-implementation); the worked example
/// uses the ticket's literal Dec-29 readings (deterministic, no hardware).
/// </summary>
public class FormulaEngineTests
{
    // The worked example's keys — the real Dec-29 readings the ticket pins (#86):
    // deterministic literals, no hardware involved.
    private const string CpuPackageKey = "cpu-0.package_power0";
    private const string GpuPackageKey = "gpu-0.gpu_package_power0";

    private const double DefaultFixedTotal = 14; // ram 5 + storage 3 + fans 4 + usb 2

    private static Dictionary<string, string> Aliases(params (string Key, string Part)[] pairs)
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, part) in pairs)
        {
            aliases[key] = part;
        }

        return aliases;
    }

    private static SensorSample PowerSensor(string key, ComponentGroup component, double value) => new()
    {
        Key = key,
        Component = component,
        Type = SensorType.Power,
        Value = value,
        Name = key,
    };

    private static IReadOnlyList<SensorAliasPartResolution> Resolve(
        Dictionary<string, string> aliases,
        params string[] publishedKeys) =>
        SensorAliasResolver.Resolve(aliases, publishedKeys);

    private static FormulaPartDecision DecisionOf(FormulaEngineResult result, string part) =>
        result.Decisions.Single(decision => decision.Part == part);

    // The fully-resolved worked-example setup (both parts mapped + present), the
    // shape most tests build on.
    private static IReadOnlyList<SensorAliasPartResolution> BothPartsMapped() =>
        Resolve(
            Aliases((CpuPackageKey, "cpu_power"), (GpuPackageKey, "gpu_power")),
            CpuPackageKey,
            GpuPackageKey);

    [Fact]
    public void WorkedExample_ReproducesTheTicketExampleToTheCent()
    {
        // The ticket's 1:1 example (real Dec-29 readings): cpu-0.package_power0 =
        // 35.35 W, gpu-0.gpu_package_power0 = 108.39 W, efficiency 0.9, fixed
        // 5 + 3 + 4 + 2 = 14 W → (35.35 + 108.39) / 0.9 + 14 = 173.71 W.
        var sensors = new[]
        {
            PowerSensor(CpuPackageKey, ComponentGroup.Cpu, 35.35),
            PowerSensor(GpuPackageKey, ComponentGroup.Gpu, 108.39),
        };

        var result = FormulaEngine.Evaluate(BothPartsMapped(), sensors, new EstimationOptions());

        // The SAME double expression the engine computes, in the SAME order — the
        // assertion is exact (no rounding inside the engine; rounding once at the
        // display layer is the established posture).
        Assert.Equal((35.35 + 108.39) / 0.9 + DefaultFixedTotal, result.OverallWatts);

        // ... and the ticket's worked example to the cent: 143.74 / 0.9 + 14 = 173.71 W.
        Assert.Equal(173.71, Math.Round(result.OverallWatts!.Value, 2, MidpointRounding.AwayFromZero));

        // Both parts resolved, each contributing its ONE mapped sensor's value.
        var cpu = DecisionOf(result, "cpu_power");
        Assert.Equal(SensorAliasPartState.MappedPresent, cpu.State);
        Assert.Equal(CpuPackageKey, cpu.MappedKey);
        Assert.Equal(35.35, cpu.ValueWatts);

        var gpu = DecisionOf(result, "gpu_power");
        Assert.Equal(SensorAliasPartState.MappedPresent, gpu.State);
        Assert.Equal(GpuPackageKey, gpu.MappedKey);
        Assert.Equal(108.39, gpu.ValueWatts);
    }

    [Theory]
    [InlineData(0.000001, 53.75, 53.75)] // the loader's minimum edge — honored
    [InlineData(0.5, 53.75, 53.75)]      // 50% VRM efficiency doubles the measured contribution
    [InlineData(0.9, 53.75, 53.75)]      // the default
    [InlineData(1.0, 53.75, 53.75)]      // the neutral valid edge: no losses
    [InlineData(0.000001, 0, 0)]         // zero measured → the fixed total ALONE ...
    [InlineData(0.5, 0, 0)]              // ... at ANY efficiency: the fixed watts are
    [InlineData(0.9, 0, 0)]              // NOT VRM-converted (they pass through the
    [InlineData(1.0, 0, 0)]              // division not at all).
    public void VrmConversion_AppliesToMeasuredPartsOnly(double efficiency, double cpuValue, double gpuValue)
    {
        var sensors = new[]
        {
            PowerSensor(CpuPackageKey, ComponentGroup.Cpu, cpuValue),
            PowerSensor(GpuPackageKey, ComponentGroup.Gpu, gpuValue),
        };
        var options = new EstimationOptions { VrmEfficiency = efficiency };

        var result = FormulaEngine.Evaluate(BothPartsMapped(), sensors, options);

        // The SAME double expression — exact (measured divided by the efficiency,
        // fixed watts added unadjusted).
        Assert.Equal((cpuValue + gpuValue) / efficiency + DefaultFixedTotal, result.OverallWatts);
    }

    [Theory]
    [InlineData(0.0)]            // division by zero — invalid (signed zero fails the
                                 // same "> 0" test — xUnit1025 forbids the duplicate)
    [InlineData(-0.5)]           // negative efficiency — invalid
    [InlineData(1.5)]            // > 1 is not a loss model — invalid (the loader's
                                 // Range contract: must be > 0 and <= 1)
    [InlineData(double.NaN)]     // not a number — invalid
    [InlineData(double.PositiveInfinity)]
    public void InvalidEfficiency_Throws_NeverDividesByZero(double efficiency)
    {
        // Ticket #86: vrm_efficiency ≤ 0 is a config error — the engine fails fast
        // rather than dividing by zero or inventing a neutral number (#53). The
        // config loader rejects these at STARTUP (fatal Range validation), so the
        // guard only fires on direct construction.
        var sensors = new[]
        {
            PowerSensor(CpuPackageKey, ComponentGroup.Cpu, 35.35),
            PowerSensor(GpuPackageKey, ComponentGroup.Gpu, 108.39),
        };
        var options = new EstimationOptions { VrmEfficiency = efficiency };

        Assert.Throws<ArgumentException>(() => FormulaEngine.Evaluate(BothPartsMapped(), sensors, options));
    }

    [Fact]
    public void UnmappedOptionalPart_IsExcluded_TheOverallPublishesWithoutIt()
    {
        // #116 cpu gating — partial resolution: cpu_power resolved, gpu_power
        // UNMAPPED (no key mapped to it). The optional part is EXCLUDED from the
        // measured sum (contributes 0 W — it no longer blocks): the overall
        // publishes WITHOUT it, 35.35 / 0.9 + 14. The resolved part still reports
        // its decision; the excluded part reports Unmapped + no value (never
        // zero-filled — #53) + Excluded=true (#116).
        var resolutions = Resolve(Aliases((CpuPackageKey, "cpu_power")), CpuPackageKey, GpuPackageKey);
        var sensors = new[]
        {
            PowerSensor(CpuPackageKey, ComponentGroup.Cpu, 35.35),
            PowerSensor(GpuPackageKey, ComponentGroup.Gpu, 108.39),
        };

        var result = FormulaEngine.Evaluate(resolutions, sensors, new EstimationOptions());

        Assert.Equal(35.35 / 0.9 + DefaultFixedTotal, result.OverallWatts);

        var cpu = DecisionOf(result, "cpu_power");
        Assert.Equal(SensorAliasPartState.MappedPresent, cpu.State);
        Assert.Equal(35.35, cpu.ValueWatts);
        Assert.False(cpu.Excluded); // resolved — contributing

        var gpu = DecisionOf(result, "gpu_power");
        Assert.Equal(SensorAliasPartState.Unmapped, gpu.State);
        Assert.Null(gpu.MappedKey);   // nothing is mapped — nothing to name
        Assert.Null(gpu.ValueWatts);  // no fabrication
        Assert.True(gpu.Excluded);    // #116: optional + unresolved → excluded
    }

    [Fact]
    public void MappedAbsentOptionalPart_IsExcluded_TheOverallPublishesWithoutIt()
    {
        // #116 cpu gating — partial resolution: cpu_power resolved, gpu_power MAPPED
        // BUT ABSENT (a key is mapped, but this machine does not publish it). The
        // optional part is EXCLUDED from the measured sum: the overall publishes
        // WITHOUT it, 35.35 / 0.9 + 14. The decision names the configured key (it
        // is a runtime data condition, NOT a resolution failure), carries no value
        // and Excluded=true (#116).
        var resolutions = Resolve(
            Aliases((CpuPackageKey, "cpu_power"), ("gpu-0.missing_power", "gpu_power")),
            CpuPackageKey,
            GpuPackageKey);
        var sensors = new[]
        {
            PowerSensor(CpuPackageKey, ComponentGroup.Cpu, 35.35),
            PowerSensor(GpuPackageKey, ComponentGroup.Gpu, 108.39), // present, but NOT the mapped key
        };

        var result = FormulaEngine.Evaluate(resolutions, sensors, new EstimationOptions());

        Assert.Equal(35.35 / 0.9 + DefaultFixedTotal, result.OverallWatts);

        var cpu = DecisionOf(result, "cpu_power");
        Assert.Equal(SensorAliasPartState.MappedPresent, cpu.State);
        Assert.Equal(35.35, cpu.ValueWatts);
        Assert.False(cpu.Excluded);

        var gpu = DecisionOf(result, "gpu_power");
        Assert.Equal(SensorAliasPartState.MappedAbsent, gpu.State);
        Assert.Equal("gpu-0.missing_power", gpu.MappedKey); // the configured key is still named
        Assert.Null(gpu.ValueWatts);                        // no fabrication
        Assert.True(gpu.Excluded);                          // #116: optional + unresolved → excluded
    }

    [Fact]
    public void UnmappedCpuPart_BlocksTheOverall_EvenWithGpuResolved()
    {
        // #116 cpu gating, other side: cpu_power is MANDATORY — unmapped, it blocks
        // the overall even though gpu_power resolves and would contribute.
        var resolutions = Resolve(Aliases((GpuPackageKey, "gpu_power")), CpuPackageKey, GpuPackageKey);
        var sensors = new[]
        {
            PowerSensor(CpuPackageKey, ComponentGroup.Cpu, 35.35),
            PowerSensor(GpuPackageKey, ComponentGroup.Gpu, 108.39),
        };

        var result = FormulaEngine.Evaluate(resolutions, sensors, new EstimationOptions());

        Assert.Null(result.OverallWatts);

        var cpu = DecisionOf(result, "cpu_power");
        Assert.Equal(SensorAliasPartState.Unmapped, cpu.State);
        Assert.False(cpu.Excluded); // required — blocking, NOT excluded

        var gpu = DecisionOf(result, "gpu_power");
        Assert.Equal(SensorAliasPartState.MappedPresent, gpu.State);
        Assert.Equal(108.39, gpu.ValueWatts);
        Assert.False(gpu.Excluded); // resolved — contributing (but the gate holds)
    }

    [Fact]
    public void MappedAbsentCpuPart_BlocksTheOverall()
    {
        // #116 cpu gating: cpu_power mapped to a key this machine does not publish —
        // still blocking (the mandatory part's data is missing), even with gpu_power
        // resolved. The decision names the configured key (runtime data condition).
        var resolutions = Resolve(
            Aliases(("cpu-0.missing_power", "cpu_power"), (GpuPackageKey, "gpu_power")),
            CpuPackageKey,
            GpuPackageKey);
        var sensors = new[]
        {
            PowerSensor(CpuPackageKey, ComponentGroup.Cpu, 35.35), // present, but NOT the mapped key
            PowerSensor(GpuPackageKey, ComponentGroup.Gpu, 108.39),
        };

        var result = FormulaEngine.Evaluate(resolutions, sensors, new EstimationOptions());

        Assert.Null(result.OverallWatts);

        var cpu = DecisionOf(result, "cpu_power");
        Assert.Equal(SensorAliasPartState.MappedAbsent, cpu.State);
        Assert.Equal("cpu-0.missing_power", cpu.MappedKey);
        Assert.Null(cpu.ValueWatts);
        Assert.False(cpu.Excluded); // required — blocking, NOT excluded

        var gpu = DecisionOf(result, "gpu_power");
        Assert.Equal(SensorAliasPartState.MappedPresent, gpu.State);
        Assert.Equal(108.39, gpu.ValueWatts);
    }

    [Fact]
    public void BothUnresolvedVariants_AreDistinguished()
    {
        // The engine's two unresolved decisions must be TELLABLE APART — #87's
        // warn-once text distinguishes "no sensor mapped to part X (add an alias)"
        // from "mapped key Y is absent on this machine (check hardware/config)":
        // the SAME part across the two variants differs in state and key (unnamed
        // vs named); neither carries a value.
        var sensors = new[] { PowerSensor(CpuPackageKey, ComponentGroup.Cpu, 35.35) };

        var noMapping = FormulaEngine.Evaluate(
            Resolve(Aliases(), CpuPackageKey), // nothing mapped at all
            sensors,
            new EstimationOptions());

        var mappedAbsent = FormulaEngine.Evaluate(
            Resolve(Aliases(("gpu-0.missing_power", "gpu_power")), CpuPackageKey), // gpu mapped, absent
            sensors,
            new EstimationOptions());

        Assert.Null(noMapping.OverallWatts);
        Assert.Null(mappedAbsent.OverallWatts);

        // gpu_power in the two variants: Unmapped (no key) vs MappedAbsent (key
        // named, hardware lacks it).
        var unmappedGpu = DecisionOf(noMapping, "gpu_power");
        var absentGpu = DecisionOf(mappedAbsent, "gpu_power");

        Assert.Equal(SensorAliasPartState.Unmapped, unmappedGpu.State);
        Assert.Null(unmappedGpu.MappedKey);
        Assert.Null(unmappedGpu.ValueWatts);

        Assert.Equal(SensorAliasPartState.MappedAbsent, absentGpu.State);
        Assert.Equal("gpu-0.missing_power", absentGpu.MappedKey);
        Assert.Null(absentGpu.ValueWatts);

        Assert.NotEqual(unmappedGpu.State, absentGpu.State);

        // #116: gpu_power is OPTIONAL — unresolved in BOTH variants, so BOTH
        // decisions carry Excluded=true (excluded from the measured sum).
        Assert.True(unmappedGpu.Excluded);
        Assert.True(absentGpu.Excluded);

        // cpu_power is unmapped in BOTH scenarios (nothing is mapped to it) and is
        // the REQUIRED part — its unresolved decisions do NOT carry Excluded
        // (they block the overall instead: OverallWatts null above).
        var cpuNoMapping = DecisionOf(noMapping, "cpu_power");
        var cpuMappedAbsent = DecisionOf(mappedAbsent, "cpu_power");
        Assert.Equal(SensorAliasPartState.Unmapped, cpuNoMapping.State);
        Assert.Equal(SensorAliasPartState.Unmapped, cpuMappedAbsent.State);
        Assert.False(cpuNoMapping.Excluded);
        Assert.False(cpuMappedAbsent.Excluded);
    }

    [Fact]
    public void ZeroAliases_LeavesEveryPartUnmappedAndNoOverall()
    {
        // The valid #83 state: no aliases configured — every part is unmapped
        // (what isn't mapped isn't used), so there is no overall value.
        var result = FormulaEngine.Evaluate(
            Resolve(Aliases(), CpuPackageKey, GpuPackageKey),
            [PowerSensor(CpuPackageKey, ComponentGroup.Cpu, 35.35)],
            new EstimationOptions());

        Assert.Null(result.OverallWatts);
        Assert.All(result.Decisions, decision =>
        {
            Assert.Equal(SensorAliasPartState.Unmapped, decision.State);
            Assert.Null(decision.MappedKey);
            Assert.Null(decision.ValueWatts);
        });

        // #116: the blocking decision is the REQUIRED part (cpu_power — Excluded
        // false); the optional part is excluded (Excluded true) but cannot carry
        // the estimate alone.
        Assert.False(DecisionOf(result, "cpu_power").Excluded);
        Assert.True(DecisionOf(result, "gpu_power").Excluded);
    }

    [Fact]
    public void DisabledEstimate_NoOverallNoDecisions()
    {
        // #7's switch posture, honored by the engine: a disabled estimate yields no
        // overall + EMPTY decisions — a decision, not a condition to warn about
        // (empty decisions keep the wiring from warning about parts while off).
        var options = new EstimationOptions { Enabled = false };

        var result = FormulaEngine.Evaluate(BothPartsMapped(), [], options);

        Assert.Null(result.OverallWatts);
        Assert.Empty(result.Decisions);
    }

    [Fact]
    public void FixedWatts_SummedAsGiven_ZeroComponentContributesNothing()
    {
        // The map is summed AS GIVEN (default merging is the loader's job — the retired
        // sum-all estimator's posture): a component set to 0 legitimately contributes nothing.
        var options = new EstimationOptions
        {
            FixedWatts = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["ram"] = 10,
                ["storage"] = 0,
                ["fans"] = 4,
                ["usb_peripherals"] = 2,
            },
        };
        var sensors = new[]
        {
            PowerSensor(CpuPackageKey, ComponentGroup.Cpu, 35.35),
            PowerSensor(GpuPackageKey, ComponentGroup.Gpu, 108.39),
        };

        var result = FormulaEngine.Evaluate(BothPartsMapped(), sensors, options);

        Assert.Equal((35.35 + 108.39) / 0.9 + 16, result.OverallWatts); // 10 + 0 + 4 + 2
    }

    [Fact]
    public void InvalidFixedWatts_ContributeZeroW()
    {
        // The retired sum-all estimator's numeric posture: watts cannot subtract from
        // the estimate — a negative or non-finite entry contributes 0 W. (The engine has
        // no diagnostic channel — ticket #86's output spec is the value + part
        // decisions; surfacing config defects is the wiring's (#87) concern.)
        var options = new EstimationOptions
        {
            FixedWatts = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["ram"] = -5,              // invalid — contributes 0
                ["storage"] = double.NaN,  // invalid — contributes 0
                ["fans"] = 4,
                ["usb_peripherals"] = 2,
            },
        };
        var sensors = new[]
        {
            PowerSensor(CpuPackageKey, ComponentGroup.Cpu, 35.35),
            PowerSensor(GpuPackageKey, ComponentGroup.Gpu, 108.39),
        };

        var result = FormulaEngine.Evaluate(BothPartsMapped(), sensors, options);

        Assert.Equal((35.35 + 108.39) / 0.9 + 6, result.OverallWatts); // 0 + 0 + 4 + 2
    }

    [Fact]
    public void Decisions_FollowTheResolverOrder()
    {
        // The decisions echo the resolver's rows 1:1 (KnownParts order —
        // deterministic); the engine adds no reordering of its own.
        var sensors = new[]
        {
            PowerSensor(CpuPackageKey, ComponentGroup.Cpu, 35.35),
            PowerSensor(GpuPackageKey, ComponentGroup.Gpu, 108.39),
        };
        var result = FormulaEngine.Evaluate(BothPartsMapped(), sensors, new EstimationOptions());

        Assert.Equal(
            SensorAliases.KnownParts,
            result.Decisions.Select(decision => decision.Part));
    }

    [Fact]
    public void MappedPresentButKeyMissingFromSensorSet_Throws()
    {
        // Wiring contract violation: the resolver's published keys and the engine's
        // value source must be the SAME sensor set (one cycle) — a MappedPresent key
        // the set does not contain is a wiring bug, failed fast (unreachable in
        // production, where #87 derives both from one set).
        var staleResolution = new[]
        {
            new SensorAliasPartResolution("cpu_power", CpuPackageKey, SensorAliasPartState.MappedPresent),
            new SensorAliasPartResolution("gpu_power", GpuPackageKey, SensorAliasPartState.MappedPresent),
        };

        Assert.Throws<ArgumentException>(() => FormulaEngine.Evaluate(staleResolution, [], new EstimationOptions()));
    }

    [Fact]
    public void NullArguments_Throw()
    {
        var resolutions = BothPartsMapped();
        var sensors = new[] { PowerSensor(CpuPackageKey, ComponentGroup.Cpu, 35.35) };

        Assert.Throws<ArgumentNullException>(() => FormulaEngine.Evaluate(null!, sensors, new EstimationOptions()));
        Assert.Throws<ArgumentNullException>(() => FormulaEngine.Evaluate(resolutions, null!, new EstimationOptions()));
        Assert.Throws<ArgumentNullException>(() => FormulaEngine.Evaluate(resolutions, sensors, null!));
    }
}
