using Cpt.Collectors.Windows;
using Cpt.Host.Diagnose;
using Cpt.Tests.Collectors.Windows;

namespace Cpt.Tests.Diagnose;

/// <summary>
/// Windows LHM probe (ticket #46): the gated open (unavailable reason passthrough), the
/// power-sensor source lines and — most importantly — the dry-run key derivation that must
/// mirror LhmCollector exactly (identifier-sorted nodes/sensors, sanitized roles with
/// occurrence suffixes, per-group indices over contributing nodes, membership by exposure,
/// refresh-failed nodes keeping their index). The monitor seam is faked — no real hardware,
/// runs on every OS.
/// </summary>
public class WindowsLhmProbeTests
{
    private static DiagnoseSection Probe(IHardwareMonitor monitor) =>
        new WindowsLhmProbe(monitor).ProbeAsync().GetAwaiter().GetResult();

    [Fact]
    public void Probe_MonitorUnavailable_ReportsTheReason()
    {
        var monitor = new FakeHardwareMonitor(openSucceeds: false, unavailableReason: "driver load refused (VM)");

        var section = Probe(monitor);

        Assert.Equal("Windows hardware sensors (LibreHardwareMonitor)", section.Title);
        Assert.Contains("driver load refused (VM)", section.Verdict);
        Assert.Contains("VMs without sensor drivers and non-admin accounts", section.Verdict);
        Assert.Empty(section.Sources);
        Assert.Equal(1, monitor.CloseCalls); // one-shot: Close runs on every path (idempotent)
    }

    [Fact]
    public void Probe_MonitorOpenButNoHardware_SaysSo()
    {
        var monitor = new FakeHardwareMonitor(hardware: []);

        var section = Probe(monitor);

        Assert.Contains("reported no supported hardware", section.Verdict);
        Assert.Empty(section.Sources);
    }

    [Fact]
    public void Probe_CpuPowerSensor_YieldsPackagePowerKey()
    {
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(
                MonitorHardwareKind.Cpu,
                "/intelcpu/0",
                "Intel Core i7-13700K",
                HardwareFixture.Temperature("/intelcpu/0/temperature/0", "Core Average", 55.0),
                HardwareFixture.Power("/intelcpu/0/power/0", "Package Power", 65.4)),
        ]);

        var section = Probe(monitor);

        Assert.Single(section.Sources);
        Assert.Equal("Intel Core i7-13700K (/intelcpu/0)", section.Sources[0].Name);
        Assert.Equal(DiagnoseSourceStatus.Readable, section.Sources[0].Status);
        Assert.Equal(["cpu-0.package_power"], section.Sources[0].Keys);
        Assert.Equal(1, monitor.CloseCalls); // handles released after the one-shot read
    }

    [Fact]
    public void Probe_NullValuedPowerSensor_IsPresentNotReadable()
    {
        // MSR/ECE power without admin rights: the sensor is exposed but valueless — the
        // collector's degradation, reported as the reason instead of silently dropped.
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(
                MonitorHardwareKind.Cpu,
                "/intelcpu/0",
                "Intel Core i7-13700K",
                HardwareFixture.Power("/intelcpu/0/power/0", "Package Power", null)),
        ]);

        var section = Probe(monitor);

        Assert.Single(section.Sources);
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, section.Sources[0].Status);
        Assert.Contains("admin privileges", section.Sources[0].Detail);
        Assert.Empty(section.Sources[0].Keys);
    }

    [Fact]
    public void Probe_NegativePower_IsAGlitch()
    {
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(
                MonitorHardwareKind.Cpu,
                "/intelcpu/0",
                "CPU",
                HardwareFixture.Power("/intelcpu/0/power/0", "Package Power", -1.0)),
        ]);

        var section = Probe(monitor);

        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, Assert.Single(section.Sources).Status);
    }

    [Fact]
    public void Probe_TemperatureOnlyNode_OccupiesNoIndexPostCut()
    {
        // Post-ticket-#45 (power-only cut): temperature sensors are no longer collected, so
        // a temperature-only node contributes to NO group (the collector's ResolveGroup
        // yields null for non-power sensors) — it occupies no index and the power node's
        // key is cpu-0.
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(
                MonitorHardwareKind.Cpu,
                "/intelcpu/0",
                "CPU 0",
                HardwareFixture.Temperature("/intelcpu/0/temperature/0", "Core Average", 50.0)),
            HardwareFixture.Hardware(
                MonitorHardwareKind.Cpu,
                "/intelcpu/1",
                "CPU 1",
                HardwareFixture.Power("/intelcpu/1/power/0", "Package Power", 88.0)),
        ]);

        var section = Probe(monitor);

        // Only the power-exposing node gets a source line — and its key is cpu-0 now.
        var source = Assert.Single(section.Sources);
        Assert.Equal("CPU 1 (/intelcpu/1)", source.Name);
        Assert.Equal(["cpu-0.package_power"], source.Keys);
    }

    [Fact]
    public void Probe_RefreshFailedNode_KeepsItsGroupIndexAndIsReported()
    {
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.FailedUpdate(MonitorHardwareKind.Cpu, "/intelcpu/0", "CPU 0"),
            HardwareFixture.Hardware(
                MonitorHardwareKind.Cpu,
                "/intelcpu/1",
                "CPU 1",
                HardwareFixture.Power("/intelcpu/1/power/0", "Package Power", 88.0)),
        ]);

        var section = Probe(monitor);

        Assert.Equal(2, section.Sources.Count);
        var failed = section.Sources[0];
        Assert.Equal("CPU 0 (/intelcpu/0)", failed.Name);
        Assert.Equal(DiagnoseSourceStatus.Unavailable, failed.Status);
        Assert.Contains("failed to refresh", failed.Detail);
        Assert.Equal(["cpu-1.package_power"], section.Sources[1].Keys); // the failed node kept index 0
    }

    [Fact]
    public void Probe_RepeatedSensorNames_GetOccurrenceSuffixes()
    {
        // Collector role rule: two sensors sanitizing to the same role get …0/…1 suffixes.
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(
                MonitorHardwareKind.Cpu,
                "/intelcpu/0",
                "CPU",
                HardwareFixture.Power("/intelcpu/0/power/0", "Package Power", 60.0),
                HardwareFixture.Power("/intelcpu/0/power/1", "Package Power", 61.0)),
        ]);

        var section = Probe(monitor);

        var source = Assert.Single(section.Sources);
        Assert.Equal(["cpu-0.package_power0", "cpu-0.package_power1"], source.Keys);
    }

    [Fact]
    public void Probe_EmptySensorName_FallsBackToKindSlug()
    {
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(
                MonitorHardwareKind.Gpu,
                "/gpu-nvidia/0",
                "GPU",
                HardwareFixture.Power("/gpu-nvidia/0/power/0", "   ", 120.0)),
        ]);

        var section = Probe(monitor);

        var source = Assert.Single(section.Sources);
        Assert.Equal(["gpu-0.power"], source.Keys); // name sanitizes to nothing → kind slug
    }

    [Fact]
    public void Probe_CrossComponentSensors_DoNotStealPowerIndices()
    {
        // Post-ticket-#45: fan/voltage sensors are no longer collected — a motherboard node
        // with ONLY fan/voltage sensors contributes to no group at all (the cross-component
        // "fans"/"voltages" groups are gone), so it never touches the cpu/motherboard power
        // indices.
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(
                MonitorHardwareKind.Motherboard,
                "/lpc/nct6779d/0",
                "NCT6779D",
                HardwareFixture.Fan("/lpc/nct6779d/0/fan/0", "System Fan", 1200.0),
                HardwareFixture.Voltage("/lpc/nct6779d/0/in0", "VIN0", 12.0)),
            HardwareFixture.Hardware(
                MonitorHardwareKind.Cpu,
                "/intelcpu/0",
                "CPU",
                HardwareFixture.Power("/intelcpu/0/power/0", "Package Power", 65.0)),
        ]);

        var section = Probe(monitor);

        var source = Assert.Single(section.Sources); // the fan/voltage-only node exposes no power sensors
        Assert.Equal(["cpu-0.package_power"], source.Keys);
    }

    [Fact]
    public void Probe_RoleNumbering_CountsPowerSensorsOnly()
    {
        // Post-ticket-#45: the collector assigns roles over its POWER candidates only — a
        // same-named temperature sensor must not consume the bare role and shift the power
        // sensor's suffix (the pre-cut probe mirrored the all-sensors assignment).
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(
                MonitorHardwareKind.Cpu,
                "/intelcpu/0",
                "CPU",
                HardwareFixture.Temperature("/intelcpu/0/temperature/0", "Package Power", 55.0),
                HardwareFixture.Power("/intelcpu/0/power/0", "Package Power", 65.0)),
        ]);

        var section = Probe(monitor);

        var source = Assert.Single(section.Sources);
        Assert.Equal(["cpu-0.package_power"], source.Keys); // bare role — the temperature twin is not a candidate
    }

    [Fact]
    public void Probe_SuperIoNode_MapsToMotherboardGroup()
    {
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(
                MonitorHardwareKind.SuperIO,
                "/lpc/nct6779d/0",
                "NCT6779D",
                HardwareFixture.Power("/lpc/nct6779d/0/power/0", "CPU Power", 45.0)),
        ]);

        var section = Probe(monitor);

        var source = Assert.Single(section.Sources);
        Assert.Equal(["motherboard-0.cpu_power"], source.Keys);
    }
}
