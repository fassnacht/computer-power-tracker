using Cpt.Core.Configuration;
using Cpt.Core.Estimation;
using Cpt.Core.Sensors;

namespace Cpt.Tests.Estimation;

/// <summary>
/// The power estimation core (ticket #7): pure, no I/O — formula (measured power sum
/// divided by the VRM efficiency, plus the fixed watts), the efficiency boundaries,
/// the zero-power-sensors posture, the invalid-value fallbacks, the precision
/// posture (no rounding inside the estimator) and the injected sensor's shape
/// (key/unit/component — the fields the publisher + HA discovery consume).
/// </summary>
public class EstimationTests
{
    private const double DefaultFixedTotal = 14; // ram 5 + storage 3 + fans 4 + usb 2

    private static HardwareSensor Sensor(
        string key,
        ComponentGroup component,
        SensorType type,
        double value,
        string? name = null) => new()
        {
            Key = key,
            Component = component,
            Type = type,
            Value = value,
            Name = name ?? key,
        };

    private static HardwareSensor CpuPower(double value = 62.5) =>
        Sensor("cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, value, "CPU Package Power");

    private static HardwareSensor GpuPower(double value = 45.0) =>
        Sensor("gpu-0.core_power", ComponentGroup.Gpu, SensorType.Power, value, "GPU Core Power");

    [Fact]
    public void Estimate_NoSensors_FixedWattsOnlyWithWarning()
    {
        // Ticket #7: no power sensors → the estimate is the fixed watts alone + a
        // warning diagnostic (the estimate stays meaningful; the log explains it).
        var result = PowerEstimator.Estimate([], new EstimationOptions());

        Assert.NotNull(result.Sensor);
        Assert.Equal(DefaultFixedTotal, result.Sensor!.Value);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("estimation:no-power-sensors", diagnostic.ConditionKey);
        Assert.Contains("14 W", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Estimate_PowerSensors_Summed_DividedByEfficiency_PlusFixedWatts()
    {
        // The formula, end to end: (62.5 + 45) / 0.9 + (5+3+4+2) — the SAME double
        // expression, so the assertion is exact (no rounding inside the estimator).
        var result = PowerEstimator.Estimate([CpuPower(), GpuPower()], new EstimationOptions());

        Assert.NotNull(result.Sensor);
        Assert.Equal(107.5 / 0.9 + DefaultFixedTotal, result.Sensor!.Value);
        Assert.Empty(result.Diagnostics);
    }

    [Theory]
    [InlineData(1.0)]   // the neutral valid edge: no losses, measured passes through
    [InlineData(0.5)]   // 50% VRM efficiency doubles the measured contribution
    [InlineData(0.000001)] // the loader's minimum edge — honored (the estimator is
                           // permissive within (0, 1]; the LOADER is the strict layer)
    public void Estimate_ValidEfficiencyBoundaries_AppliedExactly(double efficiency)
    {
        var options = new EstimationOptions { VrmEfficiency = efficiency };
        var result = PowerEstimator.Estimate([CpuPower(), GpuPower()], options);

        Assert.NotNull(result.Sensor);
        Assert.Equal(107.5 / efficiency + DefaultFixedTotal, result.Sensor!.Value);
        Assert.DoesNotContain(result.Diagnostics, d => d.ConditionKey == "estimation:invalid-vrm-efficiency");
    }

    [Theory]
    [InlineData(0.0)]            // division by zero — invalid (signed zero fails the
                                 // same "> 0" test — xUnit1025 forbids the duplicate)
    [InlineData(-0.5)]           // negative efficiency — invalid
    [InlineData(1.5)]            // > 1 is not a loss model — invalid
    [InlineData(double.NaN)]     // not a number — invalid
    [InlineData(double.PositiveInfinity)]
    public void Estimate_InvalidEfficiency_NeutralFallbackWithWarning(double efficiency)
    {
        // Documented posture (mirrors the filter's invalid-multiplier rule): the loss
        // adjustment is SKIPPED (efficiency 1.0 — neutral, never an invented number,
        // never divides by zero) + a Warning diagnostic. The config loader rejects
        // these values at STARTUP (fatal Range validation) — this guard covers
        // direct construction (tests, embedding).
        var options = new EstimationOptions { VrmEfficiency = efficiency };
        var result = PowerEstimator.Estimate([CpuPower(), GpuPower()], options);

        Assert.NotNull(result.Sensor);
        Assert.Equal(107.5 + DefaultFixedTotal, result.Sensor!.Value); // unadjusted
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("estimation:invalid-vrm-efficiency", diagnostic.ConditionKey);
    }

    [Fact]
    public void Estimate_FixedWattsComponentsSum_AsConfigured()
    {
        // The estimator sums the map AS GIVEN (default merging is the loader's job):
        // a component set to 0 legitimately contributes nothing (valid, no warning).
        var options = new EstimationOptions
        {
            FixedWatts = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["ram"] = 10,
                ["storage"] = 0,
            },
        };

        var result = PowerEstimator.Estimate([], options);

        Assert.NotNull(result.Sensor);
        Assert.Equal(10.0, result.Sensor!.Value); // 10 + 0 — no power sensors, warning expected
        Assert.Equal("estimation:no-power-sensors", Assert.Single(result.Diagnostics).ConditionKey);
    }

    [Theory]
    [InlineData(-5.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Estimate_InvalidFixedWattEntry_IgnoredWithWarning(double watts)
    {
        // Negative/non-finite watts cannot contribute to an estimate (watts cannot
        // subtract from it): Warning + the component contributes 0 W. A power sensor
        // keeps the zero-power diagnostic out of the picture for a single-diagnostic
        // assertion.
        var options = new EstimationOptions
        {
            VrmEfficiency = 1.0,
            FixedWatts = new Dictionary<string, double>(StringComparer.Ordinal) { ["ram"] = watts },
        };

        var result = PowerEstimator.Estimate([CpuPower(100)], options);

        Assert.NotNull(result.Sensor);
        Assert.Equal(100.0, result.Sensor!.Value); // the invalid entry contributes nothing
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("estimation:invalid-fixed-watts:ram", diagnostic.ConditionKey);
    }

    [Fact]
    public void Estimate_MixedFixedWatts_InvalidIgnored_ValidSummed()
    {
        var options = new EstimationOptions
        {
            VrmEfficiency = 1.0,
            FixedWatts = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["ram"] = -5,      // invalid → 0
                ["storage"] = 3,  // valid
            },
        };

        var result = PowerEstimator.Estimate([CpuPower(100)], options);

        Assert.NotNull(result.Sensor);
        Assert.Equal(103.0, result.Sensor!.Value);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("estimation:invalid-fixed-watts:ram", diagnostic.ConditionKey);
    }

    [Fact]
    public void Estimate_ConfigOverrides_FlowIntoTheEstimate()
    {
        // Custom efficiency + custom fixed map through the SAME code path the config
        // loader feeds (the loader merges defaults/rejects unknown keys; the estimator
        // consumes the resulting options).
        var options = new EstimationOptions
        {
            VrmEfficiency = 0.8,
            FixedWatts = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["ram"] = 10,
                ["storage"] = 5,
                ["fans"] = 0,
                ["usb_peripherals"] = 0,
            },
        };

        var result = PowerEstimator.Estimate([CpuPower(), GpuPower()], options);

        Assert.NotNull(result.Sensor);
        Assert.Equal(107.5 / 0.8 + 15, result.Sensor!.Value);
    }

    [Fact]
    public void Estimate_ValueIsFullPrecision_NotRoundedInsideTheEstimator()
    {
        // Precision posture: the estimate is a full-precision double — rounding happens
        // once at the display layer (SensorTableFormatter, 2 decimals); the MQTT
        // payload and Home Assistant carry the raw value.
        var result = PowerEstimator.Estimate([CpuPower(100)], new EstimationOptions());

        Assert.NotNull(result.Sensor);
        Assert.Equal(100.0 / 0.9 + DefaultFixedTotal, result.Sensor!.Value); // exact expression
        Assert.NotEqual(Math.Round(result.Sensor!.Value, 2), result.Sensor.Value); // NOT pre-rounded
    }

    [Fact]
    public void Estimate_SensorShape_RegularPowerSensorWithCollisionFreeKey()
    {
        // The injected sensor is a REGULAR HardwareSensor: the existing publisher +
        // HA discovery machinery derive unit W / device_class power / state_class
        // measurement from Type — these are the fields they consume.
        var result = PowerEstimator.Estimate([CpuPower()], new EstimationOptions());

        Assert.NotNull(result.Sensor);
        var sensor = result.Sensor!;
        Assert.Equal("motherboard-0.estimated_total_power", sensor.Key);
        Assert.Equal(PowerEstimator.EstimatedTotalPowerKey, sensor.Key);
        Assert.Equal(
            SensorKeys.Build(ComponentGroup.Motherboard, 0, "estimated_total_power"),
            sensor.Key); // scheme-compliant (the table/debug/payload paths call Component.ToKey())
        Assert.Equal(ComponentGroup.Motherboard, sensor.Component);
        Assert.Equal(SensorType.Power, sensor.Type);
        Assert.Equal("W", sensor.Unit); // Type-derived — the HA device class/unit contract
        Assert.Equal("Estimated Total Power", sensor.Name);
        Assert.Equal(PowerEstimator.EstimatedTotalPowerName, sensor.Name);

        // MQTT-topic safety of the key (single level: no '/' '+' '#').
        Assert.DoesNotContain('/', sensor.Key);
        Assert.DoesNotContain('+', sensor.Key);
        Assert.DoesNotContain('#', sensor.Key);
    }

    [Fact]
    public void Estimate_TopicKeyCollision_SkipsInjectionWithWarning()
    {
        // A sensor already carrying the estimation key (reachable via a topic_key
        // override) wins — the established "explicit user intent beats a default
        // rule" posture: warn + skip the injection (no duplicate topic/entity).
        var colliding = Sensor(
            PowerEstimator.EstimatedTotalPowerKey, ComponentGroup.Cpu, SensorType.Power, 50.0, "Claimed");
        var options = new EstimationOptions { VrmEfficiency = 1.0 };

        var result = PowerEstimator.Estimate([CpuPower(), colliding], options);

        Assert.Null(result.Sensor);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("estimation:topic-key-collision", diagnostic.ConditionKey);
        Assert.Contains(PowerEstimator.EstimatedTotalPowerKey, diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Estimate_CollisionRegardlessOfComponentGroup_SkipsInjection()
    {
        // The collision check covers the WHOLE input set: the topic key collides
        // regardless of the claiming sensor's component group (the MQTT topic is the
        // same — a storage-group sensor resolving to the estimation key still
        // collides). (Ticket #45 made SensorType single-valued, so the type-based
        // variant of this test is moot; the group-agnostic posture survives.)
        var colliding = Sensor(
            PowerEstimator.EstimatedTotalPowerKey, ComponentGroup.Storage, SensorType.Power, 40.0, "Claimed");

        var result = PowerEstimator.Estimate([CpuPower(), colliding], new EstimationOptions());

        Assert.Null(result.Sensor);
        Assert.Equal("estimation:topic-key-collision", Assert.Single(result.Diagnostics).ConditionKey);
    }

    [Fact]
    public void Estimate_Disabled_EmptyResultWithoutDiagnostics()
    {
        // estimation.enabled: false — the single source of truth for the switch lives
        // in the estimator (no host-side pre-check): no sensor, and NOT EVEN the
        // zero-power warning (a disabled estimate is a decision, not a condition).
        var result = PowerEstimator.Estimate([], new EstimationOptions { Enabled = false });

        Assert.Null(result.Sensor);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void Estimate_NonFiniteResult_SkipsInjectionWithWarning()
    {
        // Overflow guard (e.g. an absurd measured sum through a tiny efficiency): a
        // non-finite value must never reach the state payload — suppress + warn.
        var options = new EstimationOptions { VrmEfficiency = 0.000001 };
        var result = PowerEstimator.Estimate([CpuPower(1e308)], options);

        Assert.Null(result.Sensor);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("estimation:non-finite-result", diagnostic.ConditionKey);
    }

    [Fact]
    public void Estimate_NegativePowerSensor_SummedAsGiven()
    {
        // Documented posture: negative readings are a collector bug OUTSIDE the
        // estimator's scope (collectors skip unreadable/negative readings per cycle
        // by design) — the estimate neither clamps nor invents policy around them.
        var sensors = new[] { CpuPower(-10), GpuPower(50) };
        var options = new EstimationOptions { VrmEfficiency = 1.0 };

        var result = PowerEstimator.Estimate(sensors, options);

        Assert.NotNull(result.Sensor);
        Assert.Equal(40 + DefaultFixedTotal, result.Sensor!.Value); // (-10 + 50) + fixed
    }

    [Fact]
    public void Estimate_NullFixedWattsMap_ContributesNothing()
    {
        // Only reachable via direct construction (the loader + the POCO initializer
        // never produce a null map): it contributes nothing, no warning.
        var options = new EstimationOptions { VrmEfficiency = 1.0, FixedWatts = null! };
        var result = PowerEstimator.Estimate([CpuPower(100)], options);

        Assert.NotNull(result.Sensor);
        Assert.Equal(100.0, result.Sensor!.Value);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void Estimate_AllZeroFixedWattsAndNoSensors_ZeroWithWarning()
    {
        // The extreme zero posture: every component disabled (0) + no power sensors
        // → the estimate is 0 W (positive zero) + the zero-power warning.
        var options = new EstimationOptions
        {
            FixedWatts = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["ram"] = 0,
                ["storage"] = 0,
                ["fans"] = 0,
                ["usb_peripherals"] = 0,
            },
        };

        var result = PowerEstimator.Estimate([], options);

        Assert.NotNull(result.Sensor);
        // Zero-value posture: the guard keeps every fixed-watt entry non-negative and
        // no power sensor contributes, so the sum cannot go negative (or negative-zero) —
        // the estimate is exactly 0 W.
        Assert.Equal(0.0, result.Sensor!.Value);
        Assert.Equal("estimation:no-power-sensors", Assert.Single(result.Diagnostics).ConditionKey);
    }

    [Fact]
    public void Estimate_IsStateless_DiagnosticsReportedOnEveryCall()
    {
        // Purity: the estimator keeps no state — the same zero-power condition is
        // reported on EVERY call; the once-per-run dedup is the host's job
        // (SamplingWorker's condition-key logging policy).
        var options = new EstimationOptions();
        var input = new List<HardwareSensor> { CpuPower() };

        var first = PowerEstimator.Estimate(input, options);
        var second = PowerEstimator.Estimate(input, options);

        Assert.Equal(first.Sensor!.Value, second.Sensor!.Value);
        Assert.Empty(first.Diagnostics);
        Assert.Empty(second.Diagnostics);

        // ...and with the zero-power condition: both calls report it.
        var emptyFirst = PowerEstimator.Estimate([], options);
        var emptySecond = PowerEstimator.Estimate([], options);
        Assert.Equal("estimation:no-power-sensors", Assert.Single(emptyFirst.Diagnostics).ConditionKey);
        Assert.Equal("estimation:no-power-sensors", Assert.Single(emptySecond.Diagnostics).ConditionKey);

        // The input list is never mutated.
        Assert.Single(input);
    }

    [Fact]
    public void Estimate_NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => PowerEstimator.Estimate(null!, new EstimationOptions()));
        Assert.Throws<ArgumentNullException>(() => PowerEstimator.Estimate([], null!));
    }
}