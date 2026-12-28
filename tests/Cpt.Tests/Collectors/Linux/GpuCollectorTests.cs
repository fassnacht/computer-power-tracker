using Cpt.Collectors.Linux;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Microsoft.Extensions.Logging;

namespace Cpt.Tests.Collectors.Linux;

/// <summary>
/// GPU collector (ticket #3) against fixture sysfs trees and a fake process runner (never a
/// real nvidia-smi): amdgpu power/temperature/fan discovery via drm + hwmon, the
/// power1_average → power1_input → ticket-literal fallback chain, multi-hwmon preference,
/// nvidia-smi querying and parsing, instance-index continuation across vendors, graceful
/// degradation and the gpu toggle.
/// </summary>
public class GpuCollectorTests
{
    private static (GpuCollector Collector, CapturingLogger<GpuCollector> Logger) Create(
        SysFsFixture fixture,
        IProcessRunner processRunner,
        CollectorOptions? options = null)
    {
        var logger = new CapturingLogger<GpuCollector>();
        var collector = new GpuCollector(logger, options ?? new CollectorOptions(), fixture.Reader, processRunner);
        return (collector, logger);
    }

    private static IReadOnlyList<(LogLevel Level, string Message)> DebugEntries(CapturingLogger<GpuCollector> logger) =>
        logger.Entries.Where(entry => entry.Level == LogLevel.Debug).ToList();

    /// <summary>Writes a minimal AMD card fixture (vendor 0x1002 + hwmon device).</summary>
    private static void WriteAmdCard(SysFsFixture fixture, string card, string hwmon = "hwmon0")
    {
        fixture.WriteFile($"class/drm/{card}/device/vendor", "0x1002");
        fixture.WriteFile($"class/drm/{card}/device/hwmon/{hwmon}/name", "amdgpu");
    }

    [Fact]
    public async Task ReadAsync_AmdGpu_PowerTemperaturesFan_WithSemanticRoles()
    {
        using var fixture = new SysFsFixture();
        WriteAmdCard(fixture, "card0");
        var hwmon = "class/drm/card0/device/hwmon/hwmon0";
        fixture.WriteFile($"{hwmon}/power1_average", "43000000"); // µW → 43 W
        fixture.WriteFile($"{hwmon}/temp1_input", "45000");
        fixture.WriteFile($"{hwmon}/temp2_input", "62000");
        fixture.WriteFile($"{hwmon}/temp3_input", "58000");
        fixture.WriteFile($"{hwmon}/fan1_input", "1800");
        var (collector, _) = Create(fixture, new FakeProcessRunner(stdout: null)); // no NVIDIA here

        var sensors = await collector.ReadAsync();

        Assert.Equal(5, sensors.Count);
        var power = Assert.Single(sensors, sensor => sensor.Key == "gpu-0.core_power");
        Assert.Equal(43.0, power.Value, precision: 9);
        Assert.Equal(ComponentGroup.Gpu, power.Component);
        Assert.Equal(SensorType.Power, power.Type);
        Assert.Equal("W", power.Unit);
        Assert.Equal("GPU Core Power", power.Name);

        Assert.Equal(45.0, Assert.Single(sensors, sensor => sensor.Key == "gpu-0.edge_temperature").Value, precision: 9);
        Assert.Equal("GPU Edge Temperature", Assert.Single(sensors, sensor => sensor.Key == "gpu-0.edge_temperature").Name);
        Assert.Equal(62.0, Assert.Single(sensors, sensor => sensor.Key == "gpu-0.junction_temperature").Value, precision: 9);
        Assert.Equal(58.0, Assert.Single(sensors, sensor => sensor.Key == "gpu-0.memory_temperature").Value, precision: 9);

        var fan = Assert.Single(sensors, sensor => sensor.Key == "gpu-0.fan1");
        Assert.Equal(1800.0, fan.Value, precision: 9);
        Assert.Equal(SensorType.Fan, fan.Type);
        Assert.Equal("RPM", fan.Unit);
        Assert.Equal("GPU Fan", fan.Name);
    }

    [Fact]
    public async Task ReadAsync_AmdGpu_TemperatureLabels_OverrideDefaultNames()
    {
        using var fixture = new SysFsFixture();
        WriteAmdCard(fixture, "card0");
        var hwmon = "class/drm/card0/device/hwmon/hwmon0";
        fixture.WriteFile($"{hwmon}/temp2_input", "62000");
        fixture.WriteFile($"{hwmon}/temp2_label", "junction");
        var (collector, _) = Create(fixture, new FakeProcessRunner(stdout: null));

        var sensor = Assert.Single(await collector.ReadAsync());
        Assert.Equal("gpu-0.junction_temperature", sensor.Key);
        Assert.Equal("junction", sensor.Name);
    }

    [Fact]
    public async Task ReadAsync_Power1AverageMissing_FallsBackToPower1Input()
    {
        using var fixture = new SysFsFixture();
        WriteAmdCard(fixture, "card0");
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon0/power1_input", "25500000"); // no power1_average
        var (collector, _) = Create(fixture, new FakeProcessRunner(stdout: null));

        var power = Assert.Single(await collector.ReadAsync());
        Assert.Equal("gpu-0.core_power", power.Key);
        Assert.Equal(25.5, power.Value, precision: 9);
    }

    [Fact]
    public async Task ReadAsync_TicketLiteralDevicePowerPath_WhenNoHwmon()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/drm/card0/device/vendor", "0x1002"); // no hwmon device at all
        fixture.WriteFile("class/drm/card0/device/power1_average", "30000000");
        var (collector, _) = Create(fixture, new FakeProcessRunner(stdout: null));

        var power = Assert.Single(await collector.ReadAsync());
        Assert.Equal("gpu-0.core_power", power.Key);
        Assert.Equal(30.0, power.Value, precision: 9);
    }

    [Fact]
    public async Task ReadAsync_Nvidia_ViaProcessRunner_WithStableQuery()
    {
        using var fixture = new SysFsFixture(); // no drm directory at all
        var runner = new FakeProcessRunner(stdout: "65.43, 45\n55.0, 50\n");
        var (collector, _) = Create(fixture, runner);

        var sensors = await collector.ReadAsync();

        Assert.Equal(4, sensors.Count);
        Assert.Equal(65.43, Assert.Single(sensors, sensor => sensor.Key == "gpu-0.core_power").Value, precision: 9);
        Assert.Equal(45.0, Assert.Single(sensors, sensor => sensor.Key == "gpu-0.temperature").Value, precision: 9);
        Assert.Equal("GPU Temperature", Assert.Single(sensors, sensor => sensor.Key == "gpu-0.temperature").Name);
        Assert.Equal(55.0, Assert.Single(sensors, sensor => sensor.Key == "gpu-1.core_power").Value, precision: 9);
        Assert.Equal(50.0, Assert.Single(sensors, sensor => sensor.Key == "gpu-1.temperature").Value, precision: 9);

        // Exactly one nvidia-smi invocation per cycle, with the ticket's query.
        var call = Assert.Single(runner.Calls);
        Assert.Equal("nvidia-smi", call.FileName);
        Assert.Equal(
            ["--query-gpu=power.draw,temperature.gpu", "--format=csv,noheader,nounits"],
            call.Arguments);
    }

    [Fact]
    public async Task ReadAsync_NvidiaSmiUnavailable_ReturnsEmpty_AndLogsDebugOnce()
    {
        using var fixture = new SysFsFixture();
        var (collector, logger) = Create(fixture, new FakeProcessRunner(stdout: null));

        Assert.Empty(await collector.ReadAsync());
        Assert.Empty(await collector.ReadAsync());
        Assert.Empty(await collector.ReadAsync());

        // Two persistent conditions (no drm tree, no nvidia-smi) — one Debug line each, ever.
        Assert.Equal(2, DebugEntries(logger).Count);
    }

    [Fact]
    public async Task ReadAsync_NvidiaSmi_UnsupportedValues_KeepInstanceIndexStable()
    {
        using var fixture = new SysFsFixture();
        var runner = new FakeProcessRunner(stdout: "[Not Supported], [Not Supported]\n62.5, 48\n");
        var (collector, _) = Create(fixture, runner);

        var sensors = await collector.ReadAsync();

        // Row 0 reports nothing usable but still occupies gpu-0; row 1 becomes gpu-1.
        Assert.Equal(2, sensors.Count);
        Assert.Equal(62.5, Assert.Single(sensors, sensor => sensor.Key == "gpu-1.core_power").Value, precision: 9);
        Assert.Equal(48.0, Assert.Single(sensors, sensor => sensor.Key == "gpu-1.temperature").Value, precision: 9);
        Assert.DoesNotContain(sensors, sensor => sensor.Key.StartsWith("gpu-0.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_AmdAndNvidia_InstanceIndicesContinue_AcrossVendors()
    {
        using var fixture = new SysFsFixture();
        WriteAmdCard(fixture, "card0");
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon0/power1_average", "10000000"); // 10 W
        fixture.WriteFile("class/drm/card1/device/vendor", "0x10de"); // NVIDIA card under nvidia-drm: not the AMD path
        var runner = new FakeProcessRunner(stdout: "70.0, 52\n");
        var (collector, _) = Create(fixture, runner);

        var sensors = await collector.ReadAsync();

        Assert.Equal(3, sensors.Count);
        Assert.Equal(10.0, Assert.Single(sensors, sensor => sensor.Key == "gpu-0.core_power").Value, precision: 9);
        Assert.Equal(70.0, Assert.Single(sensors, sensor => sensor.Key == "gpu-1.core_power").Value, precision: 9);
        Assert.Equal(52.0, Assert.Single(sensors, sensor => sensor.Key == "gpu-1.temperature").Value, precision: 9);
    }

    [Fact]
    public async Task ReadAsync_NonAmdCard_SysfsPathSkipsIt()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/drm/card0/device/vendor", "0x10de");
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon0/power1_average", "99000000"); // must NOT be read
        var (collector, _) = Create(fixture, new FakeProcessRunner(stdout: null));

        Assert.Empty(await collector.ReadAsync());
    }

    [Fact]
    public async Task ReadAsync_ConnectorAndRenderEntries_AreIgnored()
    {
        using var fixture = new SysFsFixture();
        WriteAmdCard(fixture, "card0");
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon0/power1_average", "12000000");
        fixture.WriteFile("class/drm/card0-DP-1/vendor", "0x1002"); // connector symlink, not a card
        fixture.WriteFile("class/drm/renderD128/vendor", "0x1002"); // render node, not a card
        var (collector, _) = Create(fixture, new FakeProcessRunner(stdout: null));

        var sensors = await collector.ReadAsync();

        var power = Assert.Single(sensors, sensor => sensor.Key == "gpu-0.core_power");
        Assert.Equal(12.0, power.Value, precision: 9);
        Assert.Single(sensors, sensor => sensor.Component == ComponentGroup.Gpu && sensor.Type == SensorType.Power);
    }

    [Fact]
    public async Task ReadAsync_GpuToggleDisabled_ReturnsEmpty_WithoutQueryingNvidia()
    {
        using var fixture = new SysFsFixture();
        WriteAmdCard(fixture, "card0");
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon0/power1_average", "10000000");
        var options = new CollectorOptions();
        options.Components["gpu"].Enabled = false;
        var runner = new FakeProcessRunner(stdout: "70.0, 52\n");
        var (collector, _) = Create(fixture, runner, options);

        Assert.Empty(await collector.ReadAsync());
        Assert.Empty(runner.Calls); // disabled groups are skipped without any process work
    }

    [Fact]
    public async Task ReadAsync_AmdCard_WithMultipleHwmonDevices_UsesFirstSortedOne()
    {
        using var fixture = new SysFsFixture();
        WriteAmdCard(fixture, "card0");
        // Two hwmon devices under one card: only the first (sorted) is used — extras would
        // risk duplicate roles (hwmon1 would otherwise win nothing; hwmon0 sorts first).
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon1/power1_average", "99000000");
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon0/power1_average", "12000000");
        var (collector, logger) = Create(fixture, new FakeProcessRunner(stdout: null));

        var power = Assert.Single(await collector.ReadAsync(), sensor => sensor.Key == "gpu-0.core_power");
        Assert.Equal(12.0, power.Value, precision: 9); // hwmon0 wins over hwmon1
        Assert.Contains(DebugEntries(logger), entry => entry.Message.Contains("hwmon devices", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_CanceledToken_Throws()
    {
        using var fixture = new SysFsFixture();
        WriteAmdCard(fixture, "card0");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => Create(fixture, new FakeProcessRunner(stdout: null)).Collector.ReadAsync(cts.Token));
    }
}
