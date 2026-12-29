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
    [InlineData(ComponentGroup.Motherboard, 0, "power1", "motherboard-0.power1")]
    [InlineData(ComponentGroup.Storage, 1, "sata0_power", "storage-1.sata0_power")]
    [InlineData(ComponentGroup.Cpu, 1, "package_power0", "cpu-1.package_power0")]
    [InlineData(ComponentGroup.System, 0, "system_power", "system-0.system_power")] // ticket #118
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
            SensorKeys.Build(ComponentGroup.Gpu, 1, "core_power"),
            SensorKeys.Build(ComponentGroup.Motherboard, 0, "power1"),
            SensorKeys.Build(ComponentGroup.Motherboard, 1, "power1"),
            SensorKeys.Build(ComponentGroup.Storage, 0, "nvme0_power"),
            SensorKeys.Build(ComponentGroup.Storage, 0, "sata0_power"),
        };

        // Same component+role on a different instance must not collide.
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [InlineData("Package Power 0", "package_power_0")]
    [InlineData("package_power0", "package_power0")]
    [InlineData("GPU Core Power", "gpu_core_power")]
    [InlineData("CPU-Core", "cpu_core")]
    [InlineData("Board Power 1", "board_power_1")]
    [InlineData("  nvme   0  ", "nvme_0")]
    [InlineData("***", "")]
    public void SanitizeRole_NormalizesToKeySafeSlug(string raw, string expected)
    {
        Assert.Equal(expected, SensorKeys.SanitizeRole(raw));
    }

    [Fact]
    public void SanitizeRole_ResultIsAsciiLowercase()
    {
        var result = SensorKeys.SanitizeRole("CPU Package Power — Socket 0");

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
        var key = SensorKeys.Build(ComponentGroup.Motherboard, 12, "Board Power 3");

        Assert.DoesNotContain('#', key);
        Assert.DoesNotContain('/', key);
        Assert.DoesNotContain('+', key);
        Assert.Equal("motherboard-12.board_power_3", key);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void Build_NegativeIndex_Throws(int index)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => SensorKeys.Build(ComponentGroup.Cpu, index, "power1"));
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

    // ---- calculated grammar (ticket #84): calculated.<subsystem>.<name> ----

    [Theory]
    [InlineData("system", "overall", "calculated.system.overall")]
    [InlineData("system", "total", "calculated.system.total")]
    [InlineData("cpu", "power", "calculated.cpu.power")]
    [InlineData("s0", "n1", "calculated.s0.n1")]
    public void BuildCalculated_FollowsTheDocumentedScheme(string subsystem, string name, string expected)
    {
        Assert.Equal(expected, SensorKeys.BuildCalculated(subsystem, name));
    }

    [Fact]
    public void BuildCalculated_SameInput_SameKey_Deterministic()
    {
        Assert.Equal(
            SensorKeys.BuildCalculated("system", "overall"),
            SensorKeys.BuildCalculated("system", "overall"));
    }

    [Theory]
    [InlineData("")]            // empty segment
    [InlineData(" ")]           // whitespace
    [InlineData("System")]      // uppercase — segments are lowercase [a-z0-9]
    [InlineData("sys_tem")]     // underscore — deliberately excluded (discovery-sanitizer injectivity)
    [InlineData("sys-tem")]     // dash — MQTT topic-level character, but excluded by the grammar
    [InlineData("sys.tem")]     // dot — would add a topic level / a fourth segment
    [InlineData("sys/tem")]     // MQTT level separator
    [InlineData("sys+tem")]     // MQTT wildcard
    [InlineData("sys#tem")]     // MQTT wildcard
    [InlineData("sys tem")]     // whitespace
    public void BuildCalculated_MalformedSegment_Throws(string segment)
    {
        Assert.Throws<ArgumentException>(() => SensorKeys.BuildCalculated(segment, "overall"));
        Assert.Throws<ArgumentException>(() => SensorKeys.BuildCalculated("system", segment));
    }

    [Fact]
    public void BuildCalculated_NullSegment_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => SensorKeys.BuildCalculated(null!, "overall"));
        Assert.Throws<ArgumentNullException>(() => SensorKeys.BuildCalculated("system", null!));
    }

    [Theory]
    [InlineData("calculated.system.overall", "system", "overall")]
    [InlineData("calculated.system.total", "system", "total")]
    [InlineData("calculated.cpu.power", "cpu", "power")]
    public void TryParseCalculated_AcceptsTheScheme(string key, string expectedSubsystem, string expectedName)
    {
        Assert.True(SensorKeys.TryParseCalculated(key, out var subsystem, out var name));
        Assert.Equal(expectedSubsystem, subsystem);
        Assert.Equal(expectedName, name);
    }

    [Fact]
    public void TryParseCalculated_RoundTripsBuildCalculated()
    {
        var key = SensorKeys.BuildCalculated("system", "overall");

        Assert.True(SensorKeys.TryParseCalculated(key, out var subsystem, out var name));
        Assert.Equal("system", subsystem);
        Assert.Equal("overall", name);
        Assert.Equal(key, SensorKeys.BuildCalculated(subsystem!, name!));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("calculated")]                       // prefix alone — no segments
    [InlineData("calculated.system")]                // two segments — name missing
    [InlineData("calculated.system.overall.extra")]  // four segments — too many
    [InlineData("calculated..overall")]              // empty subsystem
    [InlineData("calculated.system.")]               // empty name
    [InlineData("CALCULATED.system.overall")]        // prefix is case-sensitive
    [InlineData("Calculated.system.overall")]
    [InlineData("calculated.sys_tem.overall")]       // underscore segment — excluded
    [InlineData("calculated.sys-tem.overall")]       // dash segment
    [InlineData("calculated.sys.tem.overall")]       // dot inside a segment (four segments)
    [InlineData("calculated.sys/tem.overall")]       // MQTT level separator
    [InlineData("calculated.sys+tem.overall")]       // MQTT wildcard
    [InlineData("calculated.sys#tem.overall")]       // MQTT wildcard
    [InlineData("calculated.sys tem.overall")]       // whitespace
    [InlineData("cpu-0.package_power0")]             // hardware key — the other grammar
    [InlineData("motherboard-0.estimated_total_power")]
    [InlineData("xcalculated.system.overall")]       // prefix must be the WHOLE first segment
    [InlineData("calculatedx.system.overall")]
    public void TryParseCalculated_MalformedOrForeignKey_IsRejected(string? key)
    {
        Assert.False(SensorKeys.TryParseCalculated(key, out var subsystem, out var name));
        Assert.Null(subsystem);
        Assert.Null(name);
    }

    [Fact]
    public void CalculatedKeys_NeverCollideWithTheHardwareGrammar()
    {
        // The disjointness the topic scheme rests on (SensorKeys class remarks): a hardware
        // key ALWAYS matches ^[a-z]+-[0-9]+\.[a-z0-9_]+$ (component key, dash, index, ONE
        // dot) and no component group is named "calculated"; a calculated key ALWAYS starts
        // with "calculated." and carries exactly TWO dots. Sample both grammars: no key of
        // one is parseable/valid as the other, and the state topics (raw keys) can never
        // collide.
        var hardwareKeys = new[]
        {
            SensorKeys.Build(ComponentGroup.Cpu, 0, "package_power0"),
            SensorKeys.Build(ComponentGroup.Gpu, 1, "core_power"),
            SensorKeys.Build(ComponentGroup.Motherboard, 0, "power1"),
            SensorKeys.Build(ComponentGroup.Storage, 2, "sata0_power"),
            "motherboard-0.estimated_total_power", // a hardware-key-shape sample (the retired estimation sensor's key — still valid grammar)
        };

        foreach (var hardwareKey in hardwareKeys)
        {
            Assert.Matches("^[a-z]+-[0-9]+\\.[a-z0-9_]+$", hardwareKey);
            Assert.False(hardwareKey.StartsWith(SensorKeys.CalculatedPrefix + SensorKeys.RoleSeparator, StringComparison.Ordinal));
            Assert.False(SensorKeys.TryParseCalculated(hardwareKey, out _, out _));
            Assert.Equal(1, hardwareKey.Count(c => c == '.'));
        }

        var calculatedKeys = new[]
        {
            SensorKeys.BuildCalculated("system", "overall"),
            SensorKeys.BuildCalculated("cpu", "power"),
            SensorKeys.BuildCalculated("s0", "n1"),
        };

        foreach (var calculatedKey in calculatedKeys)
        {
            Assert.StartsWith(SensorKeys.CalculatedPrefix + SensorKeys.RoleSeparator, calculatedKey, StringComparison.Ordinal);
            Assert.Equal(2, calculatedKey.Count(c => c == '.'));
            Assert.DoesNotContain(SensorKeys.InstanceSeparator, calculatedKey); // no dash — hardware levels always carry one
            Assert.DoesNotContain(hardwareKeys, key => string.Equals(key, calculatedKey, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void BuildCalculated_KeyIsMqttTopicSafe()
    {
        // Same safety contract as the hardware grammar (Build_KeyIsAsciiAndSafeForMqttTopics):
        // a calculated key embeds directly into ONE topic level — no level separators, no
        // wildcards, ASCII-only.
        var key = SensorKeys.BuildCalculated("system", "overall");

        Assert.Matches("^calculated\\.[a-z0-9]+\\.[a-z0-9]+$", key);
        Assert.DoesNotContain('/', key);
        Assert.DoesNotContain('+', key);
        Assert.DoesNotContain('#', key);
    }
}
