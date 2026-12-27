using Cpt.Core.Sensors;

namespace Cpt.Tests.Sensors;

/// <summary>
/// Sensor key normalization (ticket #2): keys must be deterministic, stable and follow the
/// documented <c>&lt;component&gt;-&lt;index&gt;.&lt;role&gt;</c> scheme, because they become
/// MQTT topics and Home Assistant entity ids later on.
/// </summary>
public class SensorKeysTests
{
    [Theory]
    [InlineData(ComponentGroup.Cpu, 0, "package_power0", "cpu-0.package_power0")]
    [InlineData(ComponentGroup.Gpu, 0, "core_power", "gpu-0.core_power")]
    [InlineData(ComponentGroup.Gpu, 1, "core_power", "gpu-1.core_power")]
    [InlineData(ComponentGroup.Motherboard, 0, "tmp0", "motherboard-0.tmp0")]
    [InlineData(ComponentGroup.Voltages, 0, "v12", "voltages-0.v12")]
    [InlineData(ComponentGroup.Fans, 2, "chassis_fan1", "fans-2.chassis_fan1")]
    public void Build_FollowsDocumentedScheme(ComponentGroup component, int index, string role, string expected)
    {
        Assert.Equal(expected, SensorKeys.Build(component, index, role));
    }

    [Fact]
    public void Build_SameInput_SameKey_Deterministic()
    {
        var first = SensorKeys.Build(ComponentGroup.Cpu, 0, "package_power0");
        var second = SensorKeys.Build(ComponentGroup.Cpu, 0, "package_power0");

        Assert.Equal(first, second);
    }

    [Fact]
    public void Build_DistinctSensors_DistinctKeys()
    {
        var keys = new List<string>
        {
            SensorKeys.Build(ComponentGroup.Cpu, 0, "package_power0"),
            SensorKeys.Build(ComponentGroup.Cpu, 0, "core_power0"),
            SensorKeys.Build(ComponentGroup.Cpu, 1, "package_power0"),
            SensorKeys.Build(ComponentGroup.Gpu, 0, "core_power"),
            SensorKeys.Build(ComponentGroup.Motherboard, 0, "tmp0"),
            SensorKeys.Build(ComponentGroup.Memory, 0, "temperature"),
            SensorKeys.Build(ComponentGroup.Storage, 0, "nvme0_power"),
            SensorKeys.Build(ComponentGroup.Fans, 0, "cpu_fan0"),
            SensorKeys.Build(ComponentGroup.Voltages, 0, "v12"),
            SensorKeys.Build(ComponentGroup.Temperatures, 0, "tmp0"),
        };

        // Same component+role on a different instance must not collide.
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [InlineData("Package Power 0", "package_power_0")]
    [InlineData("package_power0", "package_power0")]
    [InlineData("+12V Rail", "12v_rail")]
    [InlineData("CPU-Core", "cpu_core")]
    [InlineData("GPU Fan 1", "gpu_fan_1")]
    [InlineData("  tmp   0  ", "tmp_0")]
    [InlineData("***", "")]
    public void SanitizeRole_NormalizesToKeySafeSlug(string raw, string expected)
    {
        Assert.Equal(expected, SensorKeys.SanitizeRole(raw));
    }

    [Fact]
    public void SanitizeRole_ResultIsAsciiLowercase()
    {
        var result = SensorKeys.SanitizeRole("Temperatur (CPU) — Kern 0");

        Assert.Matches("^[a-z0-9_]*$", result);
    }

    [Fact]
    public void Build_KeyIsAsciiAndSafeForMqttTopics()
    {
        var key = SensorKeys.Build(ComponentGroup.Cpu, 0, "Package Power 0");

        Assert.Matches("^[a-z0-9]+-[0-9]+\\.[a-z0-9_]+$", key);
    }

    [Fact]
    public void Build_KeyContainsNoMqttLevelSeparatorsOrWildcards()
    {
        // Keys are embedded directly into MQTT topics (<prefix>/<host>/<key>/state) and
        // subscription filters: '/' would add a topic level, '#' and '+' are wildcards.
        var key = SensorKeys.Build(ComponentGroup.Motherboard, 12, "VRM Temperature 3");

        Assert.DoesNotContain('#', key);
        Assert.DoesNotContain('/', key);
        Assert.DoesNotContain('+', key);
        Assert.Equal("motherboard-12.vrm_temperature_3", key);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void Build_NegativeIndex_Throws(int index)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => SensorKeys.Build(ComponentGroup.Cpu, index, "tmp0"));
    }

    [Fact]
    public void Build_NullRole_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => SensorKeys.Build(ComponentGroup.Cpu, 0, null!));
    }

    [Theory]
    [InlineData("***")]
    [InlineData("   ")]
    [InlineData("___")]
    public void Build_RoleThatNormalizesToEmpty_Throws(string role)
    {
        Assert.Throws<ArgumentException>(() => SensorKeys.Build(ComponentGroup.Cpu, 0, role));
    }
}
