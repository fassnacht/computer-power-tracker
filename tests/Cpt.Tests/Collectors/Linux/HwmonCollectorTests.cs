using Cpt.Collectors.Linux;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Microsoft.Extensions.Logging;

namespace Cpt.Tests.Collectors.Linux;

/// <summary>
/// hwmon collector (ticket #3) against fixture sysfs trees: chip → component group mapping
/// (coretemp/k10temp → cpu, nvme → storage, Super I/O → motherboard/fans/voltages), unit
/// scaling (millidegrees/millivolts/microwatts), computed power (current × voltage), labels,
/// per-group instance indices (including stability under transient glitches), the negative-value
/// glitch policy (sensors AND computed power), GPU-chip ownership skip, graceful degradation
/// and toggles.
/// </summary>
public class HwmonCollectorTests
{
    private static (HwmonCollector Collector, CapturingLogger<HwmonCollector> Logger) Create(
        SysFsFixture fixture,
        CollectorOptions? options = null)
    {
        var logger = new CapturingLogger<HwmonCollector>();
        var collector = new HwmonCollector(logger, options ?? new CollectorOptions(), fixture.Reader);
        return (collector, logger);
    }

    private static IReadOnlyList<(LogLevel Level, string Message)> DebugEntries(CapturingLogger<HwmonCollector> logger) =>
        logger.Entries.Where(entry => entry.Level == LogLevel.Debug).ToList();

    [Fact]
    public async Task ReadAsync_CoreTemp_MapsToCpu_TemperaturesInCelsius()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "coretemp");
        fixture.WriteFile("class/hwmon/hwmon0/temp1_input", "45000"); // millidegrees
        fixture.WriteFile("class/hwmon/hwmon0/temp2_input", "52500");
        var (collector, _) = Create(fixture);

        var sensors = await collector.ReadAsync();

        Assert.Equal(2, sensors.Count);
        var temp1 = Assert.Single(sensors, sensor => sensor.Key == "cpu-0.temp1");
        Assert.Equal(45.0, temp1.Value, precision: 9);
        Assert.Equal(ComponentGroup.Cpu, temp1.Component);
        Assert.Equal(SensorType.Temperature, temp1.Type);
        Assert.Equal("°C", temp1.Unit);
        Assert.Equal("Coretemp temp1", temp1.Name);

        var temp2 = Assert.Single(sensors, sensor => sensor.Key == "cpu-0.temp2");
        Assert.Equal(52.5, temp2.Value, precision: 9);

        // Keys stay MQTT/HA-safe (same invariants as the fake collector's tests).
        foreach (var sensor in sensors)
        {
            Assert.Matches("^[a-z0-9]+-[0-9]+\\.[a-z0-9_]+$", sensor.Key);
            Assert.DoesNotContain('#', sensor.Key);
            Assert.DoesNotContain('/', sensor.Key);
        }
    }

    [Fact]
    public async Task ReadAsync_K10Temp_MapsToCpu()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "k10temp");
        fixture.WriteFile("class/hwmon/hwmon0/temp1_input", "38400");
        var (collector, _) = Create(fixture);

        var sensor = Assert.Single(await collector.ReadAsync());
        Assert.Equal("cpu-0.temp1", sensor.Key);
        Assert.Equal(38.4, sensor.Value, precision: 9);
    }

    [Fact]
    public async Task ReadAsync_Nvme_MapsToStorage()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "nvme");
        fixture.WriteFile("class/hwmon/hwmon0/temp1_input", "35500");
        var (collector, _) = Create(fixture);

        var sensor = Assert.Single(await collector.ReadAsync());
        Assert.Equal("storage-0.temp1", sensor.Key);
        Assert.Equal(ComponentGroup.Storage, sensor.Component);
        Assert.Equal(35.5, sensor.Value, precision: 9);
    }

    [Fact]
    public async Task ReadAsync_Nct6775_TempsFansVoltages_WithLabelsAndZeroFan()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon0/temp1_input", "38000");
        fixture.WriteFile("class/hwmon/hwmon0/fan1_input", "1250");
        fixture.WriteFile("class/hwmon/hwmon0/fan2_input", "0"); // idle fan: zero is valid
        fixture.WriteFile("class/hwmon/hwmon0/in0_input", "12120"); // millivolts
        fixture.WriteFile("class/hwmon/hwmon0/in1_input", "3340");
        fixture.WriteFile("class/hwmon/hwmon0/in1_label", "+3.3V");
        var (collector, _) = Create(fixture);

        var sensors = await collector.ReadAsync();

        Assert.Equal(5, sensors.Count);
        var temp = Assert.Single(sensors, sensor => sensor.Key == "motherboard-0.temp1");
        Assert.Equal(38.0, temp.Value, precision: 9);
        Assert.Equal("Nct6775 temp1", temp.Name);

        var fan1 = Assert.Single(sensors, sensor => sensor.Key == "fans-0.fan1");
        Assert.Equal(1250.0, fan1.Value, precision: 9);
        Assert.Equal(SensorType.Fan, fan1.Type);
        Assert.Equal("RPM", fan1.Unit);

        var fan2 = Assert.Single(sensors, sensor => sensor.Key == "fans-0.fan2");
        Assert.Equal(0.0, fan2.Value, precision: 9);

        var in0 = Assert.Single(sensors, sensor => sensor.Key == "voltages-0.in0");
        Assert.Equal(12.12, in0.Value, precision: 9);
        Assert.Equal(SensorType.Voltage, in0.Type);
        Assert.Equal("V", in0.Unit);
        Assert.Equal("Nct6775 in0", in0.Name); // no label → chip + stem

        var in1 = Assert.Single(sensors, sensor => sensor.Key == "voltages-0.in1");
        Assert.Equal(3.34, in1.Value, precision: 9);
        Assert.Equal("+3.3V", in1.Name); // label wins over the generated name
    }

    [Fact]
    public async Task ReadAsync_PowerInputs_MicroWattsToWatts_MappedByChip()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "nvme");
        fixture.WriteFile("class/hwmon/hwmon0/power1_input", "4200000");
        fixture.WriteFile("class/hwmon/hwmon1/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon1/power1_input", "15000000");
        var (collector, _) = Create(fixture);

        var sensors = await collector.ReadAsync();

        Assert.Equal(2, sensors.Count);
        var nvmePower = Assert.Single(sensors, sensor => sensor.Key == "storage-0.power1");
        Assert.Equal(4.2, nvmePower.Value, precision: 9);
        Assert.Equal(SensorType.Power, nvmePower.Type);
        Assert.Equal("W", nvmePower.Unit);

        var boardPower = Assert.Single(sensors, sensor => sensor.Key == "motherboard-0.power1");
        Assert.Equal(15.0, boardPower.Value, precision: 9);
    }

    [Fact]
    public async Task ReadAsync_ComputedPower_CurrentTimesVoltage_WhenNoDirectPower()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon0/in0_input", "1250"); // 1.25 V
        fixture.WriteFile("class/hwmon/hwmon0/curr0_input", "8000"); // 8 A → 10 W computed
        fixture.WriteFile("class/hwmon/hwmon0/in1_input", "1200");
        fixture.WriteFile("class/hwmon/hwmon0/curr1_input", "2000");
        fixture.WriteFile("class/hwmon/hwmon0/power1_input", "5000000"); // direct power wins over 1.2 V × 2 A
        var (collector, _) = Create(fixture);

        var sensors = await collector.ReadAsync();

        // in0/curr0 → computed power0; power1 stays the direct reading (no computed power1);
        // in0 and in1 both surface as voltage sensors.
        Assert.Equal(4, sensors.Count);
        var computed = Assert.Single(sensors, sensor => sensor.Key == "motherboard-0.power0");
        Assert.Equal(10.0, computed.Value, precision: 9);
        Assert.Equal(SensorType.Power, computed.Type);
        Assert.Contains("computed", computed.Name, StringComparison.Ordinal);

        var direct = Assert.Single(sensors, sensor => sensor.Key == "motherboard-0.power1");
        Assert.Equal(5.0, direct.Value, precision: 9);

        Assert.Equal(1.25, Assert.Single(sensors, sensor => sensor.Key == "voltages-0.in0").Value, precision: 9);
        Assert.Equal(1.2, Assert.Single(sensors, sensor => sensor.Key == "voltages-0.in1").Value, precision: 9);
    }

    [Fact]
    public async Task ReadAsync_GpuOwnedChips_AreSkipped_ForTheGpuCollector()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "amdgpu");
        fixture.WriteFile("class/hwmon/hwmon0/temp1_input", "50000");
        fixture.WriteFile("class/hwmon/hwmon0/power1_average", "10000000");
        fixture.WriteFile("class/hwmon/hwmon1/name", "nvidia");
        fixture.WriteFile("class/hwmon/hwmon1/temp1_input", "40000");
        fixture.WriteFile("class/hwmon/hwmon2/name", "coretemp");
        fixture.WriteFile("class/hwmon/hwmon2/temp1_input", "45000");
        var (collector, logger) = Create(fixture);

        var sensors = await collector.ReadAsync();

        // Key-space ownership: only the coretemp device survives; GPU chips belong to the
        // gpu collector (and nouveau/radeon are a documented gap).
        var sensor = Assert.Single(sensors);
        Assert.Equal("cpu-0.temp1", sensor.Key);
        Assert.DoesNotContain(sensors, s => s.Component == ComponentGroup.Gpu);
        Assert.Contains(DebugEntries(logger), entry => entry.Message.Contains("gpu collector", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_MultipleDevices_InstanceIndicesArePerComponentGroup()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "coretemp");
        fixture.WriteFile("class/hwmon/hwmon0/temp1_input", "45000");
        fixture.WriteFile("class/hwmon/hwmon1/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon1/temp1_input", "38000");
        fixture.WriteFile("class/hwmon/hwmon1/fan1_input", "1000");
        fixture.WriteFile("class/hwmon/hwmon2/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon2/temp1_input", "39000");
        fixture.WriteFile("class/hwmon/hwmon2/fan1_input", "1100");
        var (collector, _) = Create(fixture);

        var sensors = await collector.ReadAsync();

        Assert.Equal(5, sensors.Count);
        // CPU instances count only CPU chips (coretemp stays cpu-0 despite hwmon1/hwmon2).
        Assert.Equal(45.0, Assert.Single(sensors, s => s.Key == "cpu-0.temp1").Value, precision: 9);
        Assert.Equal(38.0, Assert.Single(sensors, s => s.Key == "motherboard-0.temp1").Value, precision: 9);
        Assert.Equal(39.0, Assert.Single(sensors, s => s.Key == "motherboard-1.temp1").Value, precision: 9);
        Assert.Equal(1000.0, Assert.Single(sensors, s => s.Key == "fans-0.fan1").Value, precision: 9);
        Assert.Equal(1100.0, Assert.Single(sensors, s => s.Key == "fans-1.fan1").Value, precision: 9);
    }

    [Fact]
    public async Task ReadAsync_UnparseableValue_SkipsJustThatSensor()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "coretemp");
        fixture.WriteFile("class/hwmon/hwmon0/temp1_input", "abc");
        fixture.WriteFile("class/hwmon/hwmon0/temp2_input", "50000");
        var (collector, logger) = Create(fixture);

        var sensor = Assert.Single(await collector.ReadAsync());
        Assert.Equal("cpu-0.temp2", sensor.Key);
        Assert.Equal(50.0, sensor.Value, precision: 9);
        Assert.Contains(DebugEntries(logger), entry => entry.Message.Contains("not a number", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_MissingChipName_SkipsDevice()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/temp1_input", "45000"); // no name file
        var (collector, logger) = Create(fixture);

        Assert.Empty(await collector.ReadAsync());
        Assert.Contains(DebugEntries(logger), entry => entry.Message.Contains("chip name missing", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_NoHwmonDirectory_ReturnsEmpty_AndLogsDebugOnce()
    {
        using var fixture = new SysFsFixture(); // no class/hwmon at all (container/VM case)
        var (collector, logger) = Create(fixture);

        Assert.Empty(await collector.ReadAsync());
        Assert.Empty(await collector.ReadAsync());
        Assert.Empty(await collector.ReadAsync());

        Assert.Single(DebugEntries(logger)); // persistent condition: one Debug line, no spam
    }

    [Fact]
    public async Task ReadAsync_NegativeFanValue_Skipped_TemperaturesMayGoNegative()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon0/fan1_input", "-5"); // glitch: fans cannot be negative
        fixture.WriteFile("class/hwmon/hwmon0/temp1_input", "-12000"); // cold-region sensor: valid
        var (collector, logger) = Create(fixture);

        var sensor = Assert.Single(await collector.ReadAsync());
        Assert.Equal("motherboard-0.temp1", sensor.Key);
        Assert.Equal(-12.0, sensor.Value, precision: 9);
        Assert.Contains(DebugEntries(logger), entry => entry.Message.Contains("negative", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_MotherboardToggleDisabled_KeepsFansAndVoltages()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon0/temp1_input", "38000");
        fixture.WriteFile("class/hwmon/hwmon0/fan1_input", "1250");
        fixture.WriteFile("class/hwmon/hwmon0/in0_input", "12120");
        var options = new CollectorOptions();
        options.Components["motherboard"].Enabled = false;
        var (collector, _) = Create(fixture, options);

        var sensors = await collector.ReadAsync();

        Assert.Equal(2, sensors.Count); // temp skipped; fan + voltage survive
        Assert.DoesNotContain(sensors, sensor => sensor.Component == ComponentGroup.Motherboard);
        Assert.Single(sensors, sensor => sensor.Key == "fans-0.fan1");
        Assert.Single(sensors, sensor => sensor.Key == "voltages-0.in0");
    }

    [Fact]
    public async Task ReadAsync_NegativeRailWithPositiveCurrent_NoComputedPower()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon0/in0_input", "-1250"); // glitch: negative rail
        fixture.WriteFile("class/hwmon/hwmon0/curr0_input", "8000"); // 8 A — must NOT pair with the glitch
        var (collector, logger) = Create(fixture);

        var sensors = await collector.ReadAsync();

        // Review M1: the negative rail is skipped as a voltage sensor AND excluded from the
        // computed-power pairing — a motherboard-0.power0 of −10 W would leak the glitch.
        Assert.Empty(sensors);
        Assert.DoesNotContain(sensors, sensor => sensor.Key == "motherboard-0.power0");
        Assert.Contains(DebugEntries(logger), entry => entry.Message.Contains("negative", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_NegativeCurrent_SkippedWithDebugLine()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon0/curr0_input", "-8000"); // glitch: current cannot be negative
        fixture.WriteFile("class/hwmon/hwmon0/in0_input", "1250");
        var (collector, logger) = Create(fixture);

        var sensor = Assert.Single(await collector.ReadAsync()); // only the voltage survives
        Assert.Equal("voltages-0.in0", sensor.Key);
        Assert.DoesNotContain(sensor.Key, "power"); // no computed power from a negative current
        Assert.Contains(DebugEntries(logger), entry => entry.Message.Contains("negative current", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_TransientFanGlitch_DoesNotShiftOtherDevicesIndices()
    {
        using var fixture = new SysFsFixture();
        // Two Super I/O chips, each with a fan: hwmon0's fan glitches negative this cycle.
        fixture.WriteFile("class/hwmon/hwmon0/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon0/fan1_input", "-5"); // glitch
        fixture.WriteFile("class/hwmon/hwmon1/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon1/fan1_input", "1200");
        var (collector, _) = Create(fixture);

        // Cycle 1: hwmon0's fan sensor is skipped, but the device still counts toward the Fans
        // group (stable identity — review m1): hwmon1's fan stays fans-1, NOT fans-0.
        var first = Assert.Single(await collector.ReadAsync());
        Assert.Equal("fans-1.fan1", first.Key);

        // Cycle 2: the glitch clears — hwmon0 recovers as fans-0, hwmon1 stays fans-1.
        fixture.WriteFile("class/hwmon/hwmon0/fan1_input", "1100");
        var second = await collector.ReadAsync();
        Assert.Equal(2, second.Count);
        Assert.Equal(1100.0, Assert.Single(second, sensor => sensor.Key == "fans-0.fan1").Value, precision: 9);
        Assert.Equal(1200.0, Assert.Single(second, sensor => sensor.Key == "fans-1.fan1").Value, precision: 9);
    }

    [Fact]
    public async Task ReadAsync_CanceledToken_Throws()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "coretemp");
        fixture.WriteFile("class/hwmon/hwmon0/temp1_input", "45000");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => Create(fixture).Collector.ReadAsync(cts.Token));
    }
}
