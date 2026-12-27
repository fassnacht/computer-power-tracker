using Cpt.Core.Configuration;
using Cpt.Core.Sensors;

namespace Cpt.Tests.Sensors;

/// <summary>
/// Component group and sensor type normalization, including the consistency guarantee with
/// the configuration system (collector.components uses the same normalized keys).
/// </summary>
public class ComponentGroupTests
{
    [Theory]
    [InlineData(ComponentGroup.Cpu, "cpu")]
    [InlineData(ComponentGroup.Gpu, "gpu")]
    [InlineData(ComponentGroup.Motherboard, "motherboard")]
    [InlineData(ComponentGroup.Memory, "memory")]
    [InlineData(ComponentGroup.Storage, "storage")]
    [InlineData(ComponentGroup.Fans, "fans")]
    [InlineData(ComponentGroup.Voltages, "voltages")]
    [InlineData(ComponentGroup.Temperatures, "temperatures")]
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
    public void TryParseKey_UnknownKey_ReturnsFalse(string? key)
    {
        // None (the enum default) is an explicit invalid sentinel — a failed parse must
        // never be mistaken for a real group like Cpu.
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
    [InlineData(SensorType.Temperature, "°C")]
    [InlineData(SensorType.Fan, "RPM")]
    [InlineData(SensorType.Voltage, "V")]
    public void SensorType_UnitIsFixedPerType(SensorType type, string expectedUnit)
    {
        Assert.Equal(expectedUnit, type.GetUnit());
    }

    [Fact]
    public void HardwareSensor_UnitIsDerivedFromType()
    {
        var sensor = new HardwareSensor
        {
            Key = SensorKeys.Build(ComponentGroup.Fans, 0, "cpu_fan0"),
            Component = ComponentGroup.Fans,
            Type = SensorType.Fan,
            Value = 1200,
            Name = "CPU Fan",
        };

        Assert.Equal("RPM", sensor.Unit);
        Assert.Equal("fans-0.cpu_fan0", sensor.Key);
    }
}
