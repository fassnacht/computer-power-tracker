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
        Assert.Equal("hardware", root.GetProperty("kind").GetString()); // ticket #88: the origin taxonomy
        Assert.Equal("CPU Package Power", root.GetProperty("name").GetString());
        Assert.Equal("cpu", root.GetProperty("component").GetString());
        Assert.Equal(timestamp, DateTimeOffset.Parse(root.GetProperty("timestamp").GetString()!, CultureInfo.InvariantCulture));
    }

    [Theory]
    // Ticket #88: the `kind` field — the sensor's ORIGIN (SensorKind), lower-cased like
    // `type`. The field name deliberately differs from `type` (taken by the physical
    // quantity): the two axes never collide.
    [InlineData(SensorKind.Hardware, "hardware")]
    [InlineData(SensorKind.Calculated, "calculated")]
    [InlineData(SensorKind.Estimated, "estimated")]
    public void Build_CarriesTheKindFieldPerSensorKind(SensorKind kind, string expected)
    {
        var sensor = SamplingTestDoubles.Sensor(
            "cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 62.5, "CPU Package Power", kind);

        using var document = JsonDocument.Parse(SensorStatePayload.Build(sensor, DateTimeOffset.UtcNow));
        Assert.Equal(expected, document.RootElement.GetProperty("kind").GetString());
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
    public void Build_MapsTypeAndUnit()
    {
        // Ticket #45: power is the only sensor type — the MQTT payload's type/unit pair is
        // "power"/"W" for every sensor, which is exactly what the single-value SensorType
        // enum preserves. (Ticket #88 added the separate `kind` field — the ORIGIN axis —
        // next to it; the type/unit mapping itself is unchanged.)
        var cpuPower = SamplingTestDoubles.Sensor("cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 62.5, "CPU Package Power");
        var gpuPower = SamplingTestDoubles.Sensor("gpu-0.core_power", ComponentGroup.Gpu, SensorType.Power, 285.0, "GPU Core Power");

        using var cpuJson = JsonDocument.Parse(SensorStatePayload.Build(cpuPower, DateTimeOffset.UtcNow));
        using var gpuJson = JsonDocument.Parse(SensorStatePayload.Build(gpuPower, DateTimeOffset.UtcNow));

        Assert.Equal("power", cpuJson.RootElement.GetProperty("type").GetString());
        Assert.Equal("W", cpuJson.RootElement.GetProperty("unit").GetString());
        Assert.Equal("power", gpuJson.RootElement.GetProperty("type").GetString());
        Assert.Equal("W", gpuJson.RootElement.GetProperty("unit").GetString());
    }

    [Fact]
    public void Build_NullSensor_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => SensorStatePayload.Build(null!, DateTimeOffset.UtcNow));
    }
}
