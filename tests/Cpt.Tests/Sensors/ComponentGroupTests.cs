using Cpt.Core.Configuration;
using Cpt.Core.Sensors;

namespace Cpt.Tests.Sensors;

/// <summary>
/// Component group and sensor type normalization, including the consistency guarantee with
/// the configuration system (collector.components uses the same normalized keys). Ticket
/// #45 (power-only cut): the groups/sensor types that existed for non-power telemetry are
/// gone — the removed keys must now FAIL to parse (stale config keys are inert).
/// </summary>
public class ComponentGroupTests
{
    [Theory]
    [InlineData(ComponentGroup.Cpu, "cpu")]
    [InlineData(ComponentGroup.Gpu, "gpu")]
    [InlineData(ComponentGroup.Motherboard, "motherboard")]
    [InlineData(ComponentGroup.Storage, "storage")]
    [InlineData(ComponentGroup.System, "system")] // ticket #118: the macOS whole-system power group
    public void ToKey_And_TryParseKey_RoundTrip(ComponentGroup group, string key)
    {
        Assert.Equal(key, group.ToKey());
        Assert.True(ComponentGroupExtensions.TryParseKey(key, out var parsed));
        Assert.Equal(group, parsed);
    }

    [Theory]
    [InlineData("CPU")]   // keys are lowercase by convention
    [InlineData("cpu0")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("memory")]       // ticket #45: removed groups no longer parse …
    [InlineData("fans")]
    [InlineData("voltages")]
    [InlineData("temperatures")]
    public void TryParseKey_UnknownKey_ReturnsFalse(string? key)
    {
        // None (the enum default) is an explicit invalid sentinel — a failed parse must
        // never be mistaken for a real group like Cpu. The removed non-power group keys
        // (ticket #45) land here too: a config carrying them gets the loader's
        // "unknown configuration key … (ignored)" warning and is dropped.
        Assert.Equal(ComponentGroup.None, default(ComponentGroup));

        Assert.False(ComponentGroupExtensions.TryParseKey(key, out var group));
        Assert.Equal(ComponentGroup.None, group);
    }

    [Fact]
    public void ComponentKeys_MatchConfiguredDefaultComponentNames()
    {
        var configNames = CollectorOptions.DefaultComponentNames;

        Assert.DoesNotContain(ComponentGroup.None, ComponentGroupExtensions.All);
        Assert.Equal(ComponentGroupExtensions.All.Count, configNames.Count);
        foreach (var name in configNames)
        {
            Assert.True(ComponentGroupExtensions.TryParseKey(name, out _),
                $"config component '{name}' must map to a ComponentGroup");
        }

        var domainKeys = ComponentGroupExtensions.All.Select(g => g.ToKey()).OrderBy(k => k, StringComparer.Ordinal);
        Assert.Equal(domainKeys, configNames.OrderBy(k => k, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(SensorType.Power, "W")]
    public void SensorType_UnitIsFixedPerType(SensorType type, string expectedUnit)
    {
        // Ticket #45: power is the only remaining sensor type.
        Assert.Equal(expectedUnit, type.GetUnit());
    }

    [Fact]
    public void SensorSample_UnitIsDerivedFromType()
    {
        var sensor = new SensorSample
        {
            Key = SensorKeys.Build(ComponentGroup.Gpu, 0, "core_power"),
            Component = ComponentGroup.Gpu,
            Type = SensorType.Power,
            Value = 285,
            Name = "GPU Core Power",
        };

        Assert.Equal("W", sensor.Unit);
        Assert.Equal("gpu-0.core_power", sensor.Key);
    }
}
