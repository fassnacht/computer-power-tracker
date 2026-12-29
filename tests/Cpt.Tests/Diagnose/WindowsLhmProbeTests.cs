using Cpt.Collectors.Windows;
using Cpt.Host.Diagnose;
using Cpt.Tests.Collectors.Windows;

namespace Cpt.Tests.Diagnose;

/// <summary>
/// Windows LHM probe (ticket #46): the gated open (unavailable reason passthrough), the
/// power-sensor source lines and — most importantly — the dry-run key derivation that must
/// mirror LhmCollector exactly (identifier-sorted nodes/sensors, sanitized roles with
/// occurrence suffixes, per-group indices over contributing nodes, membership by exposure,
/// refresh-failed nodes keeping their index). Plus the #53 F5 all-zero flag: a node whose
/// every power sensor reads exactly 0.0 is flagged (suspect zero-fill, PawnIO-pointing hint,
/// never a definitive blame — #77 adds ONE hedged elevation hint, only when the driver is
/// installed and the node is CPU-side) while its keys stay in the dry run. The monitor seam
/// is faked — no real hardware, runs on every OS.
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

    // ---- #53 F5: all-zero groups (zero-filled reads must not read as ordinary data) ----

    [Fact]
    public void Probe_AllZeroPowerSensors_FlaggedAsSuspect_KeysStayInDryRun()
    {
        // The detection-UNKNOWN shape (the seam's default value): every CPU-side power
        // sensor reads exactly 0.0 (LHM zero-fills the failed reads). The report must flag
        // the zeros — status stays Readable and the keys stay (the collector WOULD publish
        // them; suppression is #53 F2a's decision, not this report's) — and the wording
        // stays at "suspect" with no definitive claim: no blame (admin privileges or
        // otherwise), and no #77 elevation hint either — "installed" is not known when
        // detection is null, so nothing is added to the suspect wording.
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(
                MonitorHardwareKind.Cpu,
                "/intelcpu/0",
                "Intel Core i7-13700K",
                HardwareFixture.Power("/intelcpu/0/power/0", "Package Power", 0.0),
                HardwareFixture.Power("/intelcpu/0/power/1", "Core Power", 0.0)),
            HardwareFixture.Hardware(
                MonitorHardwareKind.Cpu,
                "/intelcpu/1",
                "Intel Core i9-13900K",
                HardwareFixture.Power("/intelcpu/1/power/0", "Package Power", 65.0)),
        ]);

        var section = Probe(monitor);

        Assert.Equal(2, section.Sources.Count);
        var zeroed = section.Sources[0]; // identifier order: /intelcpu/0 first
        Assert.Equal(DiagnoseSourceStatus.Readable, zeroed.Status); // still readable — the values came through
        Assert.Equal(["cpu-0.package_power", "cpu-0.core_power"], zeroed.Keys); // keys stay (dry-run honesty)
        Assert.Contains("exactly 0.0", zeroed.Detail);
        Assert.Contains("PawnIO", zeroed.Detail);
        Assert.Contains("suspect", zeroed.Detail);
        Assert.DoesNotContain("admin", zeroed.Detail!, StringComparison.OrdinalIgnoreCase); // no wrong blame
        Assert.DoesNotContain("privileges", zeroed.Detail!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("elevated", zeroed.Detail!); // #77: null detection → no elevation hint

        var normal = section.Sources[1];
        Assert.Equal("1 power sensor(s) readable.", normal.Detail); // the healthy node is untouched

        // The one-line verdict carries the flag too — no skimming past fabricated zeros.
        Assert.Contains("2 readable (1 all-zero — suspect zero-filled readings)", section.Verdict);
    }

    [Fact]
    public void Probe_AllZeroCpu_Ring0DriverDefinitivelyAbsent_DefinitiveFabricationHint()
    {
        // Detection says the PawnIO driver is definitively ABSENT (the only actionable
        // signal value) and the node is CPU-side: the wording may state the fabrication
        // definitively — mirroring the collector's warn-once warning (#53 F1).
        var monitor = new FakeHardwareMonitor(
            hardware:
            [
                HardwareFixture.Hardware(
                    MonitorHardwareKind.Cpu,
                    "/intelcpu/0",
                    "Intel Core i7-13700K",
                    HardwareFixture.Power("/intelcpu/0/power/0", "Package Power", 0.0)),
            ],
            ring0DriverInstalled: false);

        var section = Probe(monitor);

        var source = Assert.Single(section.Sources);
        Assert.Equal(DiagnoseSourceStatus.Readable, source.Status);
        Assert.Equal(["cpu-0.package_power"], source.Keys);
        Assert.Contains("not installed", source.Detail);
        Assert.Contains("fabricated", source.Detail);
        Assert.Contains("pawnio.eu", source.Detail); // the remedy, not a permissions guess
    }

    [Fact]
    public void Probe_AllZeroCpu_Ring0DriverInstalled_HedgedElevationHint()
    {
        // The driver is reported INSTALLED — the Dec 29 machine-session shape (#53/#77):
        // the PawnIO device denies non-elevated opens, so the CPU-side zeros persist even
        // though the registry says the driver is healthy. Never claim the fabrication
        // definitively — #77's hint stays HEDGED ("may be denied", "try running elevated"):
        // a possibility to test, not an accusation (#56's philosophy preserved).
        var monitor = new FakeHardwareMonitor(
            hardware:
            [
                HardwareFixture.Hardware(
                    MonitorHardwareKind.Cpu,
                    "/intelcpu/0",
                    "Intel Core i7-13700K",
                    HardwareFixture.Power("/intelcpu/0/power/0", "Package Power", 0.0)),
            ],
            ring0DriverInstalled: true);

        var section = Probe(monitor);

        var source = Assert.Single(section.Sources);
        Assert.Contains("suspect", source.Detail); // the base wording stays suspect
        Assert.DoesNotContain("not installed", source.Detail);
        Assert.DoesNotContain("fabricated", source.Detail);
        Assert.Contains("non-elevated", source.Detail); // #77: the hint names the case ...
        Assert.Contains("try running CPT elevated", source.Detail); // ... as a hedge, not a verdict
    }

    [Fact]
    public void Probe_AllZeroGpu_Ring0DriverInstalled_NoElevationHint()
    {
        // GPU power rides the user-mode ADL/NVAPI paths — the PawnIO device ACL does not
        // touch it (the same scoping as the definitive branch), so the #77 hint is
        // CPU-only and the GPU line stays on the plain suspect wording.
        var monitor = new FakeHardwareMonitor(
            hardware:
            [
                HardwareFixture.Hardware(
                    MonitorHardwareKind.Gpu,
                    "/gpu-nvidia/0",
                    "NVIDIA GeForce RTX 4070",
                    HardwareFixture.Power("/gpu-nvidia/0/power/0", "GPU Power", 0.0)),
            ],
            ring0DriverInstalled: true);

        var section = Probe(monitor);

        var source = Assert.Single(section.Sources);
        Assert.Contains("suspect", source.Detail);
        Assert.DoesNotContain("elevated", source.Detail);
    }

    [Fact]
    public void Probe_SomeNonZeroPower_NotFlagged()
    {
        // One non-zero reading breaks the all-zero shape — the group is NOT flagged.
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(
                MonitorHardwareKind.Cpu,
                "/intelcpu/0",
                "Intel Core i7-13700K",
                HardwareFixture.Power("/intelcpu/0/power/0", "Package Power", 0.0),
                HardwareFixture.Power("/intelcpu/0/power/1", "Core Power", 65.0)),
        ]);

        var section = Probe(monitor);

        var source = Assert.Single(section.Sources);
        Assert.Equal(DiagnoseSourceStatus.Readable, source.Status);
        Assert.Equal("2 power sensor(s) readable.", source.Detail);
        Assert.DoesNotContain("all-zero", section.Verdict);
    }

    [Fact]
    public void Probe_ZeroAndNullPower_MixedNodeIsNotAllZero()
    {
        // Strict reading of "all sensors read exactly 0.0": the null-valued sensor did not
        // READ 0.0 — the node is not all-zero (its zero key still publishes as ordinary;
        // flagged for review in #56's report — the issue's definition is taken literally).
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(
                MonitorHardwareKind.Cpu,
                "/intelcpu/0",
                "Intel Core i7-13700K",
                HardwareFixture.Power("/intelcpu/0/power/0", "Package Power", 0.0),
                HardwareFixture.Power("/intelcpu/0/power/1", "Core Power", null)),
        ]);

        var section = Probe(monitor);

        var source = Assert.Single(section.Sources);
        Assert.Equal(DiagnoseSourceStatus.Readable, source.Status);
        Assert.Equal(["cpu-0.package_power"], source.Keys);
        Assert.Equal("1 power sensor(s) readable.", source.Detail);
        Assert.DoesNotContain("all-zero", section.Verdict);
    }

    [Fact]
    public void Probe_AllZeroNonCpuNode_Ring0DriverAbsent_StaysSuspect()
    {
        // GPU power rides the user-mode ADL/NVAPI paths — PawnIO's absence does not
        // fabricate GPU readings (the same scoping as the collector's warn-once warning),
        // so the definitive fabrication claim is CPU-only; the GPU line stays "suspect".
        var monitor = new FakeHardwareMonitor(
            hardware:
            [
                HardwareFixture.Hardware(
                    MonitorHardwareKind.Gpu,
                    "/gpu-nvidia/0",
                    "NVIDIA GeForce RTX 4070",
                    HardwareFixture.Power("/gpu-nvidia/0/power/0", "GPU Power", 0.0)),
            ],
            ring0DriverInstalled: false);

        var section = Probe(monitor);

        var source = Assert.Single(section.Sources);
        Assert.Equal(DiagnoseSourceStatus.Readable, source.Status);
        Assert.Contains("suspect", source.Detail);
        Assert.DoesNotContain("fabricated", source.Detail);
        Assert.DoesNotContain("not installed", source.Detail);
    }
}
