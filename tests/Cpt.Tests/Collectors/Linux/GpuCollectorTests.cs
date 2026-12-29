using Cpt.Collectors.Linux;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Microsoft.Extensions.Logging;

namespace Cpt.Tests.Collectors.Linux;

/// <summary>
/// GPU collector (ticket #3; power-only cut, ticket #45) against fixture sysfs trees and a
/// fake process runner (never a real nvidia-smi): amdgpu power discovery via drm + hwmon
/// (temp/fan files are no longer sensor inputs), the power1_average → power1_input →
/// ticket-literal fallback chain, multi-hwmon preference, nvidia-smi power-only querying
/// and parsing, instance-index continuation across vendors, the documented nouveau/radeon
/// gap (#32 — no sensors, never zero-filled, stable indices), graceful degradation and the
/// gpu toggle.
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

    /// <summary>
    /// Writes a radeon-style card fixture (ticket #32): AMD PCI vendor (0x1002 — the card IS
    /// discovered by the AMD path) plus the hwmon chip the radeon driver registers
    /// (radeon_pm.c), with its real attribute families — temperature, PWM, frequency,
    /// voltage — and NO power file: the chip carries no power channel, so there is no
    /// power sysfs to read.
    /// </summary>
    private static void WriteRadeonCard(SysFsFixture fixture, string card)
    {
        fixture.WriteFile($"class/drm/{card}/device/vendor", "0x1002");
        fixture.WriteFile($"class/drm/{card}/device/hwmon/hwmon0/name", "radeon");
        fixture.WriteFile($"class/drm/{card}/device/hwmon/hwmon0/temp1_input", "61000");
        fixture.WriteFile($"class/drm/{card}/device/hwmon/hwmon0/pwm1", "128");
        fixture.WriteFile($"class/drm/{card}/device/hwmon/hwmon0/freq1_input", "840000000");
        fixture.WriteFile($"class/drm/{card}/device/hwmon/hwmon0/in0_input", "1050");
    }

    /// <summary>
    /// Writes a nouveau-style card fixture (ticket #32): NVIDIA PCI vendor (0x10de — not the
    /// AMD path) with a typical non-iccsense nouveau hwmon chip (temp/fan). On cards WITH
    /// current-sensing circuitry (<paramref name="iccsense"/>) the chip additionally exposes
    /// the power channel the driver really provides (power1_input + cap_max/crit — real
    /// hardware shape): the gpu collector still does not discover 0x10de cards at all, so
    /// the power file is deliberately never read (#32 documented gap).
    /// </summary>
    private static void WriteNouveauCard(SysFsFixture fixture, string card, bool iccsense = false)
    {
        fixture.WriteFile($"class/drm/{card}/device/vendor", "0x10de");
        fixture.WriteFile($"class/drm/{card}/device/hwmon/hwmon0/name", "nouveau");
        fixture.WriteFile($"class/drm/{card}/device/hwmon/hwmon0/temp1_input", "52000");
        fixture.WriteFile($"class/drm/{card}/device/hwmon/hwmon0/fan1_input", "2100");
        if (iccsense)
        {
            fixture.WriteFile($"class/drm/{card}/device/hwmon/hwmon0/power1_input", "65000000"); // µW — the kernel DOES create this on iccsense cards
            // Simplification: the kernel exposes cap_max/crit only when the VBIOS power-budget
            // table yields non-zero values — the pin's contract (nothing is read) is unaffected.
            fixture.WriteFile($"class/drm/{card}/device/hwmon/hwmon0/power1_cap_max", "100000000");
            fixture.WriteFile($"class/drm/{card}/device/hwmon/hwmon0/power1_crit", "125000000");
        }
    }

    [Fact]
    public async Task ReadAsync_AmdGpu_PowerOnly_TempAndFanFilesIgnored()
    {
        using var fixture = new SysFsFixture();
        WriteAmdCard(fixture, "card0");
        var hwmon = "class/drm/card0/device/hwmon/hwmon0";
        fixture.WriteFile($"{hwmon}/power1_average", "43000000"); // µW → 43 W
        // Ticket #45 cut: temp/fan files on the card's hwmon device are no longer sensor
        // inputs — they are ignored like labels/alarms.
        fixture.WriteFile($"{hwmon}/temp1_input", "45000");
        fixture.WriteFile($"{hwmon}/temp2_input", "62000");
        fixture.WriteFile($"{hwmon}/temp3_input", "58000");
        fixture.WriteFile($"{hwmon}/fan1_input", "1800");
        var (collector, _) = Create(fixture, new FakeProcessRunner(stdout: null)); // no NVIDIA here

        var sensors = await collector.ReadAsync();

        Assert.Single(sensors);
        var power = Assert.Single(sensors, sensor => sensor.Key == "gpu-0.core_power");
        Assert.Equal(43.0, power.Value, precision: 9);
        Assert.Equal(ComponentGroup.Gpu, power.Component);
        Assert.Equal(SensorType.Power, power.Type);
        Assert.Equal("W", power.Unit);
        Assert.Equal("GPU Core Power", power.Name);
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
        var runner = new FakeProcessRunner(stdout: "65.43\n55.0\n"); // power.draw only (ticket #45)
        var (collector, _) = Create(fixture, runner);

        var sensors = await collector.ReadAsync();

        Assert.Equal(2, sensors.Count);
        Assert.Equal(65.43, Assert.Single(sensors, sensor => sensor.Key == "gpu-0.core_power").Value, precision: 9);
        Assert.Equal(55.0, Assert.Single(sensors, sensor => sensor.Key == "gpu-1.core_power").Value, precision: 9);

        // Exactly one nvidia-smi invocation per cycle, with the power-only query.
        var call = Assert.Single(runner.Calls);
        Assert.Equal("nvidia-smi", call.FileName);
        Assert.Equal(
            ["--query-gpu=power.draw", "--format=csv,noheader,nounits"],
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
        var runner = new FakeProcessRunner(stdout: "[Not Supported]\n62.5\n");
        var (collector, _) = Create(fixture, runner);

        var sensors = await collector.ReadAsync();

        // Row 0 reports nothing usable but still occupies gpu-0; row 1 becomes gpu-1.
        var power = Assert.Single(sensors);
        Assert.Equal("gpu-1.core_power", power.Key);
        Assert.Equal(62.5, power.Value, precision: 9);
    }

    [Fact]
    public async Task ReadAsync_AmdAndNvidia_InstanceIndicesContinue_AcrossVendors()
    {
        using var fixture = new SysFsFixture();
        WriteAmdCard(fixture, "card0");
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon0/power1_average", "10000000"); // 10 W
        fixture.WriteFile("class/drm/card1/device/vendor", "0x10de"); // NVIDIA card under nvidia-drm: not the AMD path
        var runner = new FakeProcessRunner(stdout: "70.0\n");
        var (collector, _) = Create(fixture, runner);

        var sensors = await collector.ReadAsync();

        Assert.Equal(2, sensors.Count);
        Assert.Equal(10.0, Assert.Single(sensors, sensor => sensor.Key == "gpu-0.core_power").Value, precision: 9);
        Assert.Equal(70.0, Assert.Single(sensors, sensor => sensor.Key == "gpu-1.core_power").Value, precision: 9);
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

    // ---- Ticket #32 (documented gap): nouveau/radeon ----
    // Neither legacy driver offers a power source this collector reads: radeon's hwmon chip
    // carries no power channel at all; nouveau's power channel is hardware-gated to
    // current-sensing (iccsense) cards; nvidia-smi needs the proprietary driver (mutually
    // exclusive with nouveau). The decision is to DOCUMENT the gap (README "Known
    // limitations") — these tests pin the behavior behind it: no gpu sensors from these
    // drivers, never a zero-filled reading, stable instance indices, and no collision with
    // the amdgpu/nvidia key space.

    [Fact]
    public async Task ReadAsync_RadeonCard_NoPowerSysfs_NoSensors_NeverZeroFilled()
    {
        using var fixture = new SysFsFixture();
        WriteRadeonCard(fixture, "card0"); // vendor matches; the hwmon chip exists but carries no power channel
        var (collector, _) = Create(fixture, new FakeProcessRunner(stdout: null));

        var sensors = await collector.ReadAsync();

        // The card is discovered but has no readable power: the read is SKIPPED — the
        // collector must not emit a (zero-filled) gpu sensor for it.
        Assert.Empty(sensors);
    }

    [Fact]
    public async Task ReadAsync_NouveauCard_NoPowerSource_NoSensors()
    {
        using var fixture = new SysFsFixture();
        WriteNouveauCard(fixture, "card0"); // PCI 0x10de: not the AMD path; typical (non-iccsense) chip has no power file
        var (collector, _) = Create(fixture, new FakeProcessRunner(stdout: null)); // nvidia-smi: unavailable under nouveau

        Assert.Empty(await collector.ReadAsync());
    }

    [Fact]
    public async Task ReadAsync_NouveauIcsSenseCard_PowerFilePresent_StillNoSensors_DeliberateGap()
    {
        using var fixture = new SysFsFixture();
        // Real hardware shape: on current-sensing (iccsense) cards the kernel DOES create
        // power1_input on the nouveau hwmon chip. The #32 decision is deliberate
        // non-extension: 0x10de cards are not discovered at all, so the file is never read
        // — no gpu sensor is emitted (and nothing is zero-filled either).
        WriteNouveauCard(fixture, "card0", iccsense: true);
        var (collector, _) = Create(fixture, new FakeProcessRunner(stdout: null));

        Assert.Empty(await collector.ReadAsync());
    }

    [Fact]
    public async Task ReadAsync_RadeonAmdNouveauCards_OnlyAmdGpuEmits_IndicesStayStable()
    {
        using var fixture = new SysFsFixture();
        WriteRadeonCard(fixture, "card0"); // index 0: discovered, no power → no sensor, index kept for stability
        WriteAmdCard(fixture, "card1");    // index 1: the only readable power
        fixture.WriteFile("class/drm/card1/device/hwmon/hwmon0/power1_average", "43000000"); // µW → 43 W
        WriteNouveauCard(fixture, "card2"); // PCI 0x10de: not discovered, occupies no index
        var (collector, _) = Create(fixture, new FakeProcessRunner(stdout: null));

        var sensors = await collector.ReadAsync();

        // No key-space collision (ticket #32 acceptance): radeon/nouveau emit nothing; the
        // radeon card keeps gpu-0 reserved, so the amdgpu card stays gpu-1 across cycles.
        var power = Assert.Single(sensors, sensor => sensor.Key == "gpu-1.core_power");
        Assert.Equal(43.0, power.Value, precision: 9);
        Assert.DoesNotContain(sensors, sensor => sensor.Key == "gpu-0.core_power");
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
