using Cpt.Collectors.Linux;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Microsoft.Extensions.Logging;

namespace Cpt.Tests.Collectors.Linux;

/// <summary>
/// hwmon collector (ticket #3; power-only cut, ticket #45) against fixture sysfs trees:
/// power-only chip → component group mapping (nvme → storage, everything else →
/// motherboard), unit scaling (microwatts; millivolts × milliamperes for the computed
/// pairing), temp/fan/voltage files are no longer sensor inputs, labels, per-group
/// instance indices (including stability under transient glitches and index-free
/// temp-only devices), the negative-power glitch policy, GPU-chip ownership skip
/// (including the documented nouveau/radeon gap, #32), graceful degradation and toggles.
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
    public async Task ReadAsync_TempAndFanFiles_AreNotSensorInputs_AnyMore()
    {
        using var fixture = new SysFsFixture();
        // Ticket #45 cut: temp/fan files are ignored like labels/alarms; bare rails
        // (in* without curr*) no longer surface as voltage sensors either.
        fixture.WriteFile("class/hwmon/hwmon0/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon0/temp1_input", "38000");
        fixture.WriteFile("class/hwmon/hwmon0/fan1_input", "1250");
        fixture.WriteFile("class/hwmon/hwmon0/in0_input", "12120");
        fixture.WriteFile("class/hwmon/hwmon0/in1_input", "3340");
        var (collector, _) = Create(fixture);

        var sensors = await collector.ReadAsync();

        Assert.Empty(sensors);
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

        // Ticket #45: non-nvme, non-GPU chips (Super I/O, coretemp, …) all land in the
        // motherboard group — the hwmon collector no longer produces cpu sensors
        // (CPU power comes from the rapl collector).
        var boardPower = Assert.Single(sensors, sensor => sensor.Key == "motherboard-0.power1");
        Assert.Equal(15.0, boardPower.Value, precision: 9);
        Assert.Equal(ComponentGroup.Motherboard, boardPower.Component);

        // Keys stay MQTT/HA-safe (same invariants as the fake collector's tests).
        foreach (var sensor in sensors)
        {
            Assert.Matches("^[a-z0-9]+-[0-9]+\\.[a-z0-9_]+$", sensor.Key);
            Assert.DoesNotContain('#', sensor.Key);
            Assert.DoesNotContain('/', sensor.Key);
        }
    }

    [Fact]
    public async Task ReadAsync_PowerLabel_UsedAsName_WhenPresent()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon0/power1_input", "15000000");
        fixture.WriteFile("class/hwmon/hwmon0/power1_label", "Board Power");
        fixture.WriteFile("class/hwmon/hwmon1/name", "nct6775"); // second device, no label
        fixture.WriteFile("class/hwmon/hwmon1/power1_input", "5000000");
        var (collector, _) = Create(fixture);

        var sensors = await collector.ReadAsync();

        Assert.Equal(2, sensors.Count);
        Assert.Equal("Board Power", Assert.Single(sensors, s => s.Key == "motherboard-0.power1").Name);
        Assert.Equal("Nct6775 power1", Assert.Single(sensors, s => s.Key == "motherboard-1.power1").Name);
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

        // Ticket #45: rails/currents feed ONLY the computed pairing — no voltage sensors
        // anymore. in0/curr0 → computed power0; power1 stays the direct reading (no
        // computed power1); in1/curr1 are not computed either (channel has direct power).
        Assert.Equal(2, sensors.Count);
        var computed = Assert.Single(sensors, sensor => sensor.Key == "motherboard-0.power0");
        Assert.Equal(10.0, computed.Value, precision: 9);
        Assert.Equal(SensorType.Power, computed.Type);
        Assert.Contains("computed", computed.Name, StringComparison.Ordinal);

        var direct = Assert.Single(sensors, sensor => sensor.Key == "motherboard-0.power1");
        Assert.Equal(5.0, direct.Value, precision: 9);
    }

    [Fact]
    public async Task ReadAsync_GpuOwnedChips_AreSkipped_ForTheGpuCollector()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "amdgpu");
        fixture.WriteFile("class/hwmon/hwmon0/power1_average", "10000000");
        fixture.WriteFile("class/hwmon/hwmon1/name", "nvidia");
        fixture.WriteFile("class/hwmon/hwmon1/power1_input", "40000000");
        fixture.WriteFile("class/hwmon/hwmon2/name", "coretemp");
        fixture.WriteFile("class/hwmon/hwmon2/power1_input", "45000000");
        var (collector, logger) = Create(fixture);

        var sensors = await collector.ReadAsync();

        // Key-space ownership: only the coretemp device survives; GPU chips belong to the
        // gpu collector (and nouveau/radeon are a documented gap — see the next test).
        // Ticket #45: coretemp power lands in the motherboard group (the cpu group is rapl's alone).
        var sensor = Assert.Single(sensors);
        Assert.Equal("motherboard-0.power1", sensor.Key);
        Assert.DoesNotContain(sensors, s => s.Component == ComponentGroup.Gpu);
        Assert.Contains(DebugEntries(logger), entry => entry.Message.Contains("gpu collector", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_NouveauAndRadeonChips_Skipped_DocumentedGapTicket32()
    {
        using var fixture = new SysFsFixture();
        // Ticket #32: the nouveau/radeon gap is DOCUMENTED (README "Known limitations") and
        // deliberate. The power files below are real-hardware-shaped: nouveau's hwmon chip
        // exposes power1_input on current-sensing (iccsense) cards; radeon's chip carries no
        // power channel at all (there the file is hypothetical). Either way they pin the
        // ownership boundary — even a chip that DOES expose power files must not claim the
        // gpu collector's key space, and must not shift the indices of devices that do
        // contribute.
        fixture.WriteFile("class/hwmon/hwmon0/name", "nouveau");
        fixture.WriteFile("class/hwmon/hwmon0/power1_input", "9000000");
        fixture.WriteFile("class/hwmon/hwmon1/name", "radeon");
        fixture.WriteFile("class/hwmon/hwmon1/power1_input", "8000000");
        fixture.WriteFile("class/hwmon/hwmon2/name", "coretemp");
        fixture.WriteFile("class/hwmon/hwmon2/power1_input", "45000000");
        var (collector, logger) = Create(fixture);

        var sensors = await collector.ReadAsync();

        // Only coretemp survives — and it keeps motherboard-0 (the skipped GPU chips
        // occupy no index): no gpu-group key collides with the hwmon group.
        var sensor = Assert.Single(sensors);
        Assert.Equal("motherboard-0.power1", sensor.Key);
        Assert.Equal(45.0, sensor.Value, precision: 9);
        Assert.DoesNotContain(sensors, s => s.Component == ComponentGroup.Gpu);
        Assert.Contains(DebugEntries(logger), entry => entry.Message.Contains("gpu collector", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_MultipleDevices_InstanceIndicesArePerComponentGroup()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "nvme");
        fixture.WriteFile("class/hwmon/hwmon0/power1_input", "4200000");
        fixture.WriteFile("class/hwmon/hwmon1/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon1/power1_input", "15000000");
        fixture.WriteFile("class/hwmon/hwmon2/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon2/power1_input", "16000000");
        var (collector, _) = Create(fixture);

        var sensors = await collector.ReadAsync();

        Assert.Equal(3, sensors.Count);
        // The storage device does not inflate the motherboard instance numbers.
        Assert.Equal(4.2, Assert.Single(sensors, s => s.Key == "storage-0.power1").Value, precision: 9);
        Assert.Equal(15.0, Assert.Single(sensors, s => s.Key == "motherboard-0.power1").Value, precision: 9);
        Assert.Equal(16.0, Assert.Single(sensors, s => s.Key == "motherboard-1.power1").Value, precision: 9);
    }

    [Fact]
    public async Task ReadAsync_TempOnlyDevice_OccupiesNoGroupIndex()
    {
        using var fixture = new SysFsFixture();
        // Ticket #45: a device exposing only temp/fan files contributes nothing AND
        // occupies no group index — the first power-bearing device stays motherboard-0.
        fixture.WriteFile("class/hwmon/hwmon0/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon0/temp1_input", "38000");
        fixture.WriteFile("class/hwmon/hwmon0/fan1_input", "1250");
        fixture.WriteFile("class/hwmon/hwmon1/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon1/power1_input", "15000000");
        var (collector, _) = Create(fixture);

        var sensor = Assert.Single(await collector.ReadAsync());
        Assert.Equal("motherboard-0.power1", sensor.Key);
    }

    [Fact]
    public async Task ReadAsync_UnparseableValue_SkipsJustThatSensor()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon0/power1_input", "abc");
        fixture.WriteFile("class/hwmon/hwmon0/power2_input", "5000000");
        var (collector, logger) = Create(fixture);

        var sensor = Assert.Single(await collector.ReadAsync());
        Assert.Equal("motherboard-0.power2", sensor.Key);
        Assert.Equal(5.0, sensor.Value, precision: 9);
        Assert.Contains(DebugEntries(logger), entry => entry.Message.Contains("not a number", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_MissingChipName_SkipsDevice()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/power1_input", "4200000"); // no name file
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
    public async Task ReadAsync_NegativePower_SkippedWithDebugLine()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon0/power1_input", "-5"); // glitch: power cannot be negative
        var (collector, logger) = Create(fixture);

        // Ticket #45: temp files are no longer sensor inputs, so the negative-temperature
        // exception is gone — every collected value is power and negative is a glitch.
        Assert.Empty(await collector.ReadAsync());
        Assert.Contains(DebugEntries(logger), entry => entry.Message.Contains("negative", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_GlitchedDirectPower_FallsThroughToComputedPairing()
    {
        using var fixture = new SysFsFixture();
        // The value-conditional directPowerChannels rule (#45) — pinned for the #46
        // diagnose mirror (ticket #46 review N4; the interaction was unpinned on both
        // sides): a negative power1_input is a glitch, so the channel does NOT join
        // directPowerChannels and the in1 × curr1 pairing still publishes the computed
        // power1 (12 V × 2 A = 24 W). Unparseable/unreadable power files fall through
        // identically (the read/parse branch precedes the add).
        fixture.WriteFile("class/hwmon/hwmon0/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon0/power1_input", "-5"); // glitch — does NOT block the pairing
        fixture.WriteFile("class/hwmon/hwmon0/in1_input", "12000"); // 12 V rail
        fixture.WriteFile("class/hwmon/hwmon0/curr1_input", "2000"); // 2 A rail → 24 W computed
        var (collector, logger) = Create(fixture);

        var sensor = Assert.Single(await collector.ReadAsync());
        Assert.Equal("motherboard-0.power1", sensor.Key);
        Assert.Equal(24.0, sensor.Value, precision: 9);
        Assert.Contains("computed", sensor.Name, StringComparison.Ordinal);
        Assert.Contains(DebugEntries(logger), entry => entry.Message.Contains("negative", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_MotherboardToggleDisabled_StoragePowerSurvives()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon0/power1_input", "15000000");
        fixture.WriteFile("class/hwmon/hwmon1/name", "nvme");
        fixture.WriteFile("class/hwmon/hwmon1/power1_input", "4200000");
        var options = new CollectorOptions();
        options.Components["motherboard"].Enabled = false;
        var (collector, _) = Create(fixture, options);

        var sensors = await collector.ReadAsync();

        // The toggle is per group: the board power is skipped, the drive power survives.
        var sensor = Assert.Single(sensors);
        Assert.Equal("storage-0.power1", sensor.Key);
        Assert.DoesNotContain(sensors, sensor => sensor.Component == ComponentGroup.Motherboard);
    }

    [Fact]
    public async Task ReadAsync_NegativeRailWithPositiveCurrent_SilentlyExcludedFromPairing()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon0/in0_input", "-1250"); // glitch: negative rail
        fixture.WriteFile("class/hwmon/hwmon0/curr0_input", "8000"); // 8 A — must NOT pair with the glitch
        var (collector, logger) = Create(fixture);

        var sensors = await collector.ReadAsync();

        // Review M1 kept for the cut: the negative rail is excluded from the computed-power
        // pairing — a motherboard-0.power0 of −10 W would leak the glitch. Ticket #45: the
        // exclusion is SILENT now (there is no voltage sensor to skip and log anymore).
        Assert.Empty(sensors);
        Assert.DoesNotContain(DebugEntries(logger), entry => entry.Message.Contains("negative", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_NegativeCurrent_SilentlyExcludedFromPairing()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon0/curr0_input", "-8000"); // glitch: current cannot be negative
        fixture.WriteFile("class/hwmon/hwmon0/in0_input", "1250");
        var (collector, logger) = Create(fixture);

        var sensors = await collector.ReadAsync();

        // No computed power from a negative current — and no standalone sensor either
        // (ticket #45: rails/currents are pairing inputs only).
        Assert.Empty(sensors);
        Assert.DoesNotContain(DebugEntries(logger), entry => entry.Message.Contains("negative", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_TransientPowerGlitch_DoesNotShiftOtherDevicesIndices()
    {
        using var fixture = new SysFsFixture();
        // Two Super I/O chips, each with a power input: hwmon0's power glitches negative
        // this cycle.
        fixture.WriteFile("class/hwmon/hwmon0/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon0/power1_input", "-5"); // glitch
        fixture.WriteFile("class/hwmon/hwmon1/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon1/power1_input", "12000000");
        var (collector, _) = Create(fixture);

        // Cycle 1: hwmon0's power sensor is skipped, but the device still counts toward the
        // motherboard group (stable identity — review m1): hwmon1's power stays
        // motherboard-1, NOT motherboard-0.
        var first = Assert.Single(await collector.ReadAsync());
        Assert.Equal("motherboard-1.power1", first.Key);

        // Cycle 2: the glitch clears — hwmon0 recovers as motherboard-0, hwmon1 stays motherboard-1.
        fixture.WriteFile("class/hwmon/hwmon0/power1_input", "11000000");
        var second = await collector.ReadAsync();
        Assert.Equal(2, second.Count);
        Assert.Equal(11.0, Assert.Single(second, sensor => sensor.Key == "motherboard-0.power1").Value, precision: 9);
        Assert.Equal(12.0, Assert.Single(second, sensor => sensor.Key == "motherboard-1.power1").Value, precision: 9);
    }

    [Fact]
    public async Task ReadAsync_CanceledToken_Throws()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon0/power1_input", "15000000");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => Create(fixture).Collector.ReadAsync(cts.Token));
    }
}
