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
        string name) => new()
        {
            Key = key,
            Component = component,
            Type = type,
            Value = value,
            Name = name,
        };

    private static string[] Lines(string table)
    {
        var lines = table.Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        if (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1); // trailing newline from the last row
        }

        return lines.ToArray();
    }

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
            Sensor("cpu#0/package_power0", ComponentGroup.Cpu, SensorType.Power, 62.5, "CPU Package Power"),
            Sensor("gpu#0/core_power", ComponentGroup.Gpu, SensorType.Power, 285.0, "GPU Core Power"),
        };

        var table = SensorTableFormatter.Format(sensors);
        var lines = Lines(table);

        Assert.Equal(sensors.Length + 1, lines.Length); // header + one row per sensor
        Assert.Contains("KEY", lines[0]);
        Assert.Contains("COMPONENT", lines[0]);
        Assert.Contains("TYPE", lines[0]);
        Assert.Contains("VALUE", lines[0]);
        Assert.Contains("UNIT", lines[0]);
        Assert.Contains("NAME", lines[0]);

        foreach (var sensor in sensors)
        {
            Assert.Contains(lines, line => line.Contains(sensor.Key, StringComparison.Ordinal));
            Assert.Contains(lines, line => line.Contains(sensor.Name, StringComparison.Ordinal));
            Assert.Contains(lines, line => line.Contains(sensor.Unit, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Format_ColumnsAreAligned_AcrossRows()
    {
        var sensors = new[]
        {
            Sensor("a#0/x", ComponentGroup.Cpu, SensorType.Power, 1.0, "Tiny"),
            Sensor("much_longer_key#1/y", ComponentGroup.Motherboard, SensorType.Temperature, 2.0, "A much longer name"),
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
        Assert.StartsWith("temperature", lines[2].Substring(typeColumn), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1200.0, "1200")]
    [InlineData(12.12, "12.12")]
    [InlineData(48.324, "48.32")]
    [InlineData(0.0, "0")]
    [InlineData(0.125, "0.13")] // exactly representable midpoint, away-from-zero rounding
    public void Format_ValueIsRoundedToTwoDecimalsInvariant(double value, string expected)
    {
        var sensors = new[]
        {
            Sensor("voltages#0/v12", ComponentGroup.Voltages, SensorType.Voltage, value, "Rail"),
        };

        var lines = Lines(SensorTableFormatter.Format(sensors));

        // VALUE cell: after KEY/COMPONENT/TYPE columns; just assert the formatted token occurs.
        Assert.Contains(expected, lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public void Format_ShowsTypeInLowerCaseAndUnitFromType()
    {
        var sensors = new[]
        {
            Sensor("fans#0/cpu_fan0", ComponentGroup.Fans, SensorType.Fan, 1200.0, "CPU Fan"),
        };

        var lines = Lines(SensorTableFormatter.Format(sensors));

        Assert.Contains("fan", lines[1], StringComparison.Ordinal);
        Assert.Contains("RPM", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public void Format_NullSensors_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => SensorTableFormatter.Format(null!));
    }
}
