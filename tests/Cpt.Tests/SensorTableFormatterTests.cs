using Cpt.Core.Sensors;
using Cpt.Host;

namespace Cpt.Tests;

/// <summary>
/// Aligned table formatting for <c>--list-sensors</c> output (ticket #2).
/// </summary>
public class SensorTableFormatterTests
{
    private static HardwareSensor Sensor(
        string key,
        ComponentGroup component,
        SensorType type,
        double value,
        string name,
        SensorKind kind = SensorKind.Hardware) => new()
        {
            Key = key,
            Component = component,
            Type = type,
            Kind = kind,
            Value = value,
            Name = name,
        };

    private static string[] Lines(string table) =>
        table.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();

    [Fact]
    public void Format_EmptyList_ReturnsEmptyString()
    {
        Assert.Equal(string.Empty, SensorTableFormatter.Format([]));
    }

    [Fact]
    public void Format_ContainsHeaderAndAllSensors()
    {
        var sensors = new[]
        {
            Sensor("cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 62.5, "CPU Package Power"),
            Sensor("gpu-0.core_power", ComponentGroup.Gpu, SensorType.Power, 285.0, "GPU Core Power"),
        };

        var table = SensorTableFormatter.Format(sensors);
        var lines = Lines(table);

        Assert.Equal(sensors.Length + 1, lines.Length); // header + one row per sensor
        Assert.Contains("KEY", lines[0]);
        Assert.Contains("COMPONENT", lines[0]);
        Assert.Contains("TYPE", lines[0]);
        Assert.Contains("KIND", lines[0]); // ticket #88: the origin taxonomy column
        Assert.Contains("VALUE", lines[0]);
        Assert.Contains("UNIT", lines[0]);
        Assert.Contains("NAME", lines[0]);

        foreach (var sensor in sensors)
        {
            Assert.Contains(lines, line => line.Contains(sensor.Key, StringComparison.Ordinal));
            Assert.Contains(lines, line => line.Contains(sensor.Name, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Format_HasNoTrailingNewline()
    {
        var table = SensorTableFormatter.Format(
        [
            Sensor("cpu-0.power1", ComponentGroup.Cpu, SensorType.Power, 54.0, "CPU Power"),
        ]);

        Assert.False(table.EndsWith('\n'));
        Assert.Equal(2, Lines(table).Length);
    }

    [Fact]
    public void Format_ColumnsAreAligned_AcrossRows()
    {
        var sensors = new[]
        {
            Sensor("a-0.x", ComponentGroup.Cpu, SensorType.Power, 1.0, "Tiny"),
            Sensor("much_longer_key-1.y", ComponentGroup.Motherboard, SensorType.Power, 2.0, "A much longer name"),
        };

        var lines = Lines(SensorTableFormatter.Format(sensors));

        // KEY column width = longest key (19) + 2 separator spaces → component column starts at 21.
        const int componentColumn = 21;
        Assert.StartsWith("COMPONENT", lines[0].Substring(componentColumn), StringComparison.Ordinal);
        Assert.StartsWith("cpu", lines[1].Substring(componentColumn), StringComparison.Ordinal);
        Assert.StartsWith("motherboard", lines[2].Substring(componentColumn), StringComparison.Ordinal);

        // TYPE column: component column width = max("COMPONENT", "motherboard") = 11, + 2 separator.
        const int typeColumn = componentColumn + 11 + 2;
        Assert.StartsWith("TYPE", lines[0].Substring(typeColumn), StringComparison.Ordinal);
        Assert.StartsWith("power", lines[1].Substring(typeColumn), StringComparison.Ordinal);
        Assert.StartsWith("power", lines[2].Substring(typeColumn), StringComparison.Ordinal);

        // KIND column (ticket #88): type column width = max("TYPE", "power") = 5, + 2 separator.
        const int kindColumn = typeColumn + 5 + 2;
        Assert.StartsWith("KIND", lines[0].Substring(kindColumn), StringComparison.Ordinal);
        Assert.StartsWith("hardware", lines[1].Substring(kindColumn), StringComparison.Ordinal);
        Assert.StartsWith("hardware", lines[2].Substring(kindColumn), StringComparison.Ordinal);
    }

    [Theory]
    // Ticket #88: the KIND cell renders the sensor's ORIGIN, lower-cased (the same
    // convention as the TYPE column's quantity).
    [InlineData(SensorKind.Hardware, "hardware")]
    [InlineData(SensorKind.Calculated, "calculated")]
    [InlineData(SensorKind.Estimated, "estimated")]
    public void Format_ShowsKindInLowerCase(SensorKind kind, string expected)
    {
        // Single sensor: KEY("cpu-0.x" = 7) + 2 + COMPONENT(max("COMPONENT", "cpu") = 9)
        // + 2 + TYPE("power" = 5) + 2 = 27 → the KIND cell.
        const int kindColumn = 27;
        var sensors = new[]
        {
            Sensor("cpu-0.x", ComponentGroup.Cpu, SensorType.Power, 1.0, "X", kind),
        };

        var lines = Lines(SensorTableFormatter.Format(sensors));

        Assert.Equal(expected, lines[1].Substring(kindColumn, expected.Length).TrimEnd());
    }

    [Theory]
    [InlineData(1200.0, "1200")]
    [InlineData(12.12, "12.12")]
    [InlineData(48.324, "48.32")]
    [InlineData(0.0, "0")]
    [InlineData(0.125, "0.13")]  // exactly representable midpoint, away-from-zero rounding
    [InlineData(-12.5, "-12.5")]
    [InlineData(-0.004, "0")]    // negative zero must render as "0", not "-0"
    public void Format_ValueIsRoundedToTwoDecimalsInvariant(double value, string expected)
    {
        // Single known sensor so the VALUE cell position is deterministic:
        // KEY("storage-0.nvme0_power" = 21) + 2 + COMPONENT(max("COMPONENT", "storage") = 9)
        // + 2 + TYPE("power" = 5) + 2 + KIND(max("KIND", "hardware") = 8, ticket #88) + 2 = 51.
        const int valueColumn = 51;
        var sensors = new[]
        {
            Sensor("storage-0.nvme0_power", ComponentGroup.Storage, SensorType.Power, value, "NVMe 0 Power"),
        };

        var lines = Lines(SensorTableFormatter.Format(sensors));

        // Assert the exact VALUE cell (not a substring that could also match the key, e.g. "0").
        var cell = lines[1].Substring(valueColumn, Math.Max(5, expected.Length)).TrimEnd();
        Assert.Equal(expected, cell);
    }

    [Fact]
    public void Format_ShowsTypeInLowerCaseAndUnitFromType()
    {
        var sensors = new[]
        {
            Sensor("gpu-0.core_power", ComponentGroup.Gpu, SensorType.Power, 285.0, "GPU Core Power"),
        };

        var lines = Lines(SensorTableFormatter.Format(sensors));

        // KEY("gpu-0.core_power" = 16) + 2 + COMPONENT(max("COMPONENT", "gpu") = 9) + 2 = 29
        // → TYPE cell (width max("TYPE", "power") = 5); + 2 + KIND(max("KIND", "hardware") = 8,
        // ticket #88) + 2 + VALUE(max("VALUE", "285") = 5) + 2 = 53 → UNIT cell (width max("UNIT", "W") = 4).
        Assert.Equal("power", lines[1].Substring(29, 5).TrimEnd());
        Assert.Equal("W", lines[1].Substring(53, 4).TrimEnd());
    }

    [Fact]
    public void Format_NullSensors_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => SensorTableFormatter.Format(null!));
    }

    [Fact]
    public void FormatValue_EdgeValues_RoundAwayFromZeroAndNormalizeNegativeZero()
    {
        // The sampling worker's debug lines share this helper (ticket #14 review N2): both
        // output paths must render edge values identically — e.g. -0.004 rounds to negative
        // zero and normalizes to "0", never "-0".
        Assert.Equal("0", SensorTableFormatter.FormatValue(-0.004));
        Assert.Equal("0", SensorTableFormatter.FormatValue(0.0));
        Assert.Equal("-0.01", SensorTableFormatter.FormatValue(-0.006)); // genuinely negative
        Assert.Equal("12.12", SensorTableFormatter.FormatValue(12.124));
        Assert.Equal("1200", SensorTableFormatter.FormatValue(1200.0)); // trailing zeros trimmed
    }
}
