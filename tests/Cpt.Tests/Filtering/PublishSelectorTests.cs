using Cpt.Core.Configuration;
using Cpt.Core.Filtering;
using Cpt.Core.Sensors;
using Cpt.Tests.Sampling;

namespace Cpt.Tests.Filtering;

/// <summary>
/// The publish-defaults gate (ticket #88): pure, table-driven unit tests for
/// <see cref="PublishSelector"/> — the final selection between the cycle's sensor set
/// (post filter pipeline + overall injection) and everything downstream (stdout table,
/// debug lines, publisher hand-off → state topics + HA discovery). The maintainer-locked
/// default publish set: <b>{aliased hardware} ∪ {calculated}</b> — raw UNALIASED
/// hardware sensors are off unless <c>publish.hardware: true</c>, and the hardware
/// toggle governs the RAW sensors ONLY (an aliased sensor is decided by
/// <c>publish.aliases</c> alone — no double-publish). Estimated values feed the
/// formula only: there is NO publish toggle for them (Dec 29 maintainer decision) —
/// they never pass the gate. No broker, no host — the gate is a pure function of
/// (sensors, alias map, publish config).
/// </summary>
public class PublishSelectorTests
{
    private static readonly HardwareSensor AliasedCpu =
        SamplingTestDoubles.Sensor("cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 62.5, "CPU Package Power");

    private static readonly HardwareSensor RawStorage =
        SamplingTestDoubles.Sensor("storage-0.nvme0_power", ComponentGroup.Storage, SensorType.Power, 4.2, "NVMe 0 Power");

    private static readonly HardwareSensor Overall =
        SamplingTestDoubles.Sensor(
            "calculated.system.overall", ComponentGroup.Motherboard, SensorType.Power, 133.44,
            "System Overall Power", SensorKind.Calculated);

    private static readonly Dictionary<string, string> CpuAlias = new(StringComparer.Ordinal)
    {
        ["cpu-0.package_power0"] = "cpu_power",
    };

    // ---- the maintainer-locked default publish set ----

    [Fact]
    public void Select_DefaultOptions_PublishesAliasedHardwareAndCalculated_Only()
    {
        // The DEFAULT publish set (no toggles touched): {aliased hardware} ∪
        // {calculated} — the aliased sensor publishes, the calculated overall
        // publishes, the RAW unaliased sensor is suppressed.
        var sensors = new[] { AliasedCpu, RawStorage, Overall };

        var selected = PublishSelector.Select(sensors, CpuAlias, new PublishOptions());

        Assert.Equal(
            new[] { "cpu-0.package_power0", "calculated.system.overall" },
            selected.Select(sensor => sensor.Key));
    }

    [Fact]
    public void Select_RawUnaliasedSensor_OffByDefault_OptInViaHardware()
    {
        // "can be turned on later": the raw sensor is off by default and publish.hardware:
        // true re-admits it (the raw sensors are the opt-in set).
        var sensors = new[] { AliasedCpu, RawStorage };

        Assert.DoesNotContain("storage-0.nvme0_power", PublishSelector.Select(sensors, CpuAlias, new PublishOptions()).Select(s => s.Key));
        Assert.Contains(
            "storage-0.nvme0_power",
            PublishSelector.Select(sensors, CpuAlias, new PublishOptions { Hardware = true }).Select(s => s.Key));
    }

    // ---- the no-double-publish contract: the hardware toggle governs RAW only ----

    [Theory]
    [InlineData(false, false)] // aliases off, hardware off → the aliased sensor is suppressed
    [InlineData(true, false)]  // hardware ON must NOT re-admit the aliased sensor (it rides `aliases` alone)
    public void Select_AliasedSensor_IsDecidedByTheAliasesToggleAlone(bool hardware, bool expectedPublished)
    {
        var sensors = new[] { AliasedCpu };
        var options = new PublishOptions { Hardware = hardware, Aliases = false };

        var selected = PublishSelector.Select(sensors, CpuAlias, options);

        Assert.Equal(expectedPublished ? 1 : 0, selected.Count);
    }

    [Fact]
    public void Select_HardwareOn_NeverDoublePublishesAnAliasedSensor()
    {
        // BOTH toggles on: the aliased sensor appears EXACTLY ONCE (the gate is a
        // filter, not a union — a sensor the alias map claims is decided by `aliases`
        // alone, so `hardware: true` cannot add a second copy of it).
        var sensors = new[] { AliasedCpu, RawStorage };
        var options = new PublishOptions { Hardware = true, Aliases = true };

        var selected = PublishSelector.Select(sensors, CpuAlias, options);

        Assert.Equal(2, selected.Count);
        Assert.Single(selected, sensor => sensor.Key == "cpu-0.package_power0");
    }

    // ---- the calculated toggle ----

    [Fact]
    public void Select_CalculatedToggle_OffSuppressesTheOverall()
    {
        var sensors = new[] { AliasedCpu, Overall };
        var options = new PublishOptions { Calculated = false };

        Assert.DoesNotContain("calculated.system.overall", PublishSelector.Select(sensors, CpuAlias, options).Select(s => s.Key));
    }

    // ---- estimated: never published, no toggle exists ----

    [Fact]
    public void Select_EstimatedSensor_IsNeverPublished_EvenWithEveryToggleOn()
    {
        // The Dec 29 maintainer decision: estimated values feed the formula ONLY —
        // there is deliberately no `estimated:` publish key, and the gate fails the
        // kind closed under EVERY toggle combination.
        var estimated = SamplingTestDoubles.Sensor(
            "motherboard-0.estimated_total_power", ComponentGroup.Motherboard, SensorType.Power, 14.0,
            "Estimated Fixed Watts", SensorKind.Estimated);
        var sensors = new[] { estimated };
        var everyToggleOn = new PublishOptions { Hardware = true, Aliases = true, Calculated = true };

        Assert.Empty(PublishSelector.Select(sensors, CpuAlias, everyToggleOn));
        Assert.Empty(PublishSelector.Select(sensors, CpuAlias, new PublishOptions()));
    }

    // ---- purity + argument contract ----

    [Fact]
    public void Select_PreservesOrder_AndDoesNotMutateTheInput()
    {
        var sensors = new[] { RawStorage, AliasedCpu, Overall };
        var options = new PublishOptions { Hardware = true };

        var selected = PublishSelector.Select(sensors, CpuAlias, options);

        // Input order preserved (the gate filters, it never sorts); the input list is
        // untouched.
        Assert.Equal(new[] { "storage-0.nvme0_power", "cpu-0.package_power0", "calculated.system.overall" }, selected.Select(s => s.Key));
        Assert.Equal(3, sensors.Length);
    }

    [Fact]
    public void Select_EmptyInput_YieldsEmpty()
    {
        Assert.Empty(PublishSelector.Select([], CpuAlias, new PublishOptions()));
    }

    [Fact]
    public void Select_NullArguments_Throw()
    {
        var options = new PublishOptions();
        var sensors = new[] { AliasedCpu };

        Assert.Throws<ArgumentNullException>(() => PublishSelector.Select(null!, CpuAlias, options));
        Assert.Throws<ArgumentNullException>(() => PublishSelector.Select(sensors, null!, options));
        Assert.Throws<ArgumentNullException>(() => PublishSelector.Select(sensors, CpuAlias, null!));
    }

    [Fact]
    public void Select_AliasMembership_KeysOffTheSensorsCurrentKey()
    {
        // Alias membership is the sensor's CURRENT key (post topic_key override — the
        // same key view the formula resolver sees). A sensor that ARRIVES at a key the
        // alias map claims is aliased for gate purposes, whatever its original key was;
        // a sensor whose original key is claimed but whose current key differs is raw.
        var claimedKey = SamplingTestDoubles.Sensor("cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 1.0, "N");
        var overridden = SamplingTestDoubles.Sensor("renamed-away", ComponentGroup.Cpu, SensorType.Power, 1.0, "N");

        // "renamed-away" is NOT in the alias map → raw → off by default ...
        Assert.Empty(PublishSelector.Select(new[] { overridden }, CpuAlias, new PublishOptions()));
        // ... while the sensor sitting AT the mapped key is aliased → on by default.
        Assert.Single(PublishSelector.Select(new[] { claimedKey }, CpuAlias, new PublishOptions()));
    }
}
