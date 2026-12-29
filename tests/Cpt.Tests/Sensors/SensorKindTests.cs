using Cpt.Core.Sensors;

namespace Cpt.Tests.Sensors;

/// <summary>
/// Sensor kind (ticket #84): the ORIGIN taxonomy — Hardware / Calculated / Estimated — and
/// its default on the sensor model. The kind is model-level only until ticket #88 exposes it
/// across logs/payload/HA (the MQTT state payload and the CLI table keep their pre-#84
/// shapes — nothing reads the kind yet).
/// </summary>
public class SensorKindTests
{
    [Fact]
    public void SensorKind_IsTheThreeValueOriginTaxonomy()
    {
        // The maintainer decision (Dec 29): three first-class sensor origins. The full
        // taxonomy + publish defaults land in #88; this pins the enum's shape itself.
        Assert.Equal(
            [SensorKind.Hardware, SensorKind.Calculated, SensorKind.Estimated],
            Enum.GetValues<SensorKind>());
    }

    [Fact]
    public void HardwareSensor_KindDefaultsToHardware()
    {
        // Collector-produced sensors are hardware by construction — the default must not
        // require every construction site to say so (the collector producers keep compiling
        // unchanged; the formula engine's overall — live since #87 — sets the kind
        // explicitly to Calculated).
        var sensor = new HardwareSensor
        {
            Key = SensorKeys.Build(ComponentGroup.Cpu, 0, "package_power0"),
            Component = ComponentGroup.Cpu,
            Type = SensorType.Power,
            Value = 62.5,
            Name = "CPU Package Power",
        };

        Assert.Equal(SensorKind.Hardware, sensor.Kind);
    }

    [Fact]
    public void HardwareSensor_KindIsSettable_PerConstructionSite()
    {
        var calculated = new HardwareSensor
        {
            Key = SensorKeys.BuildCalculated("system", "overall"),
            Component = ComponentGroup.Motherboard, // the test-feed fixture's group choice — see EndToEndTestDoubles
            Type = SensorType.Power,
            Kind = SensorKind.Calculated,
            Value = 42.0,
            Name = "System Overall Power",
        };

        Assert.Equal(SensorKind.Calculated, calculated.Kind);
        Assert.Equal("calculated.system.overall", calculated.Key);
        Assert.Equal("W", calculated.Unit); // unit still derives from the QUANTITY (Power) — kind does not touch it
    }

    [Fact]
    public void HardwareSensor_WithExpression_PreservesKind()
    {
        // The filter pipeline's final projection folds overrides via `with` — the kind must
        // survive the copy untouched (it is origin metadata, not a resolved input).
        var sensor = new HardwareSensor
        {
            Key = SensorKeys.BuildCalculated("system", "overall"),
            Component = ComponentGroup.Motherboard,
            Type = SensorType.Power,
            Kind = SensorKind.Calculated,
            Value = 42.0,
            Name = "System Overall Power",
        };

        var overridden = sensor with { Name = "Renamed" };

        Assert.Equal(SensorKind.Calculated, overridden.Kind);
        Assert.Equal(sensor.Key, overridden.Key);
    }
}
