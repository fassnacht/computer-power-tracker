using System.Globalization;
using System.Text.Json;
using Cpt.Core.Sensors;
using Cpt.Mqtt;
using Cpt.Tests.Sampling;

namespace Cpt.Tests.Mqtt;

/// <summary>
/// Sensor state payload (ticket #4): stable camelCase JSON shape with invariant number
/// formatting (System.Text.Json) — the contract Home Assistant discovery will parse.
/// </summary>
public class SensorStatePayloadTests
{
    [Fact]
    public void Build_ProducesCamelCaseJsonWithAllFields()
    {
        var sensor = SamplingTestDoubles.Sensor(
            "cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 62.5, "CPU Package Power");
        var timestamp = new DateTimeOffset(2026, 12, 28, 12, 30, 45, TimeSpan.Zero);

        var payload = SensorStatePayload.Build(sensor, timestamp);
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;

        Assert.Equal(62.5, root.GetProperty("value").GetDouble());
        Assert.Equal("W", root.GetProperty("unit").GetString());
        Assert.Equal("power", root.GetProperty("type").GetString());
        Assert.Equal("CPU Package Power", root.GetProperty("name").GetString());
        Assert.Equal("cpu", root.GetProperty("component").GetString());
        Assert.Equal(timestamp, DateTimeOffset.Parse(root.GetProperty("timestamp").GetString()!, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Build_NumberFormattingIsRoundTripInvariant()
    {
        // Directory.Build.props sets InvariantGlobalization=true (no real cultures exist in
        // this build), so the invariant contract is asserted directly: System.Text.Json's
        // shortest round-trippable format — values survive a parse round-trip exactly, and
        // tricky magnitudes use invariant scientific notation (never culture-dependent).
        var tricky = SamplingTestDoubles.Sensor(
            "cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 1.0 / 3.0, "Third");
        var payload = SensorStatePayload.Build(tricky, DateTimeOffset.UtcNow);

        using var document = JsonDocument.Parse(payload);
        Assert.Equal(1.0 / 3.0, document.RootElement.GetProperty("value").GetDouble());
        Assert.Contains("0.3333333333333333", payload, StringComparison.Ordinal);

        var huge = SamplingTestDoubles.Sensor(
            "cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 1e30, "Huge");
        var hugePayload = SensorStatePayload.Build(huge, DateTimeOffset.UtcNow);
        using var hugeDocument = JsonDocument.Parse(hugePayload);
        Assert.Equal(1e30, hugeDocument.RootElement.GetProperty("value").GetDouble());
    }

    [Fact]
    public void Build_MapsTypeAndUnitPerSensorType()
    {
        var fan = SamplingTestDoubles.Sensor("fans-0.fan1", ComponentGroup.Fans, SensorType.Fan, 1200, "Fan");
        var voltage = SamplingTestDoubles.Sensor("voltages-0.v12", ComponentGroup.Voltages, SensorType.Voltage, 12.1, "+12V");

        using var fanJson = JsonDocument.Parse(SensorStatePayload.Build(fan, DateTimeOffset.UtcNow));
        using var voltageJson = JsonDocument.Parse(SensorStatePayload.Build(voltage, DateTimeOffset.UtcNow));

        Assert.Equal("fan", fanJson.RootElement.GetProperty("type").GetString());
        Assert.Equal("RPM", fanJson.RootElement.GetProperty("unit").GetString());
        Assert.Equal("voltage", voltageJson.RootElement.GetProperty("type").GetString());
        Assert.Equal("V", voltageJson.RootElement.GetProperty("unit").GetString());
    }

    [Fact]
    public void Build_NullSensor_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => SensorStatePayload.Build(null!, DateTimeOffset.UtcNow));
    }
}
