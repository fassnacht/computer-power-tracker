using Cpt.Collectors.Windows;
using Cpt.Host.Diagnose;
using Cpt.Tests.Collectors.Linux;
using Cpt.Tests.Collectors.macOS;
using Cpt.Tests.Collectors.Windows;

namespace Cpt.Tests.Diagnose;

/// <summary>
/// Diagnose report assembly (ticket #46): platform probe composition (explicit test-seam
/// flags — every path runs on any OS), the degradation guard (a throwing probe must not
/// crash the report), key aggregation (sorted + deduplicated), the script-friendly
/// readability signal and cancellation propagation. The Linux fixture is colon-free so the
/// integration-style tests run on every CI leg.
/// </summary>
public class DiagnoseRunnerTests
{
    private static SysFsFixture BuildColonFreeFixture()
    {
        var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "nct6775");
        fixture.WriteFile("class/hwmon/hwmon0/power1_input", "12500000");
        fixture.WriteFile("class/power_supply/BAT0/type", "Battery");
        return fixture;
    }

    [Fact]
    public async Task RunAsync_LinuxPlatform_ComposesTheLinuxProbes()
    {
        using var fixture = BuildColonFreeFixture();
        var runner = new DiagnoseRunner(
            linux: true,
            windows: false,
            macos: false,
            seams: new DiagnoseSeams { Sysfs = fixture.Reader, Filesystem = new FakeDiagnoseFilesystem() },
            extraProbes: null);

        var report = await runner.RunAsync();

        Assert.Equal("Linux", report.Platform);
        Assert.Equal(
            ["CPU package power (RAPL / powercap)", "Board & storage power (hwmon)", "GPU power", "Battery / power supply (informational)"],
            report.Sections.Select(section => section.Title));
        Assert.Equal(["motherboard-0.power1"], report.WouldPublishKeys);
        Assert.True(report.HasReadablePowerSource);
    }

    [Fact]
    public async Task RunAsync_WindowsPlatform_ComposesTheWindowsProbes()
    {
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(
                MonitorHardwareKind.Cpu,
                "/intelcpu/0",
                "CPU",
                HardwareFixture.Power("/intelcpu/0/power/0", "Package Power", 65.0)),
        ]);
        var runner = new DiagnoseRunner(
            linux: false,
            windows: true,
            macos: false,
            seams: new DiagnoseSeams
            {
                HardwareMonitor = monitor,
                BatteryProbe = new FakeBatteryStatusProbe(new BatteryStatus(BatteryProbeOutcome.Present, "87% charge")),
            },
            extraProbes: null);

        var report = await runner.RunAsync();

        Assert.Equal("Windows", report.Platform);
        Assert.Equal(
            ["Windows hardware sensors (LibreHardwareMonitor)", "Battery (informational)"],
            report.Sections.Select(section => section.Title));
        Assert.Equal(["cpu-0.package_power"], report.WouldPublishKeys);
        Assert.True(report.HasReadablePowerSource);
    }

    [Fact]
    public async Task RunAsync_UnsupportedPlatform_ReportsTheGap()
    {
        // No Linux, no Windows, no macOS (ticket #111 added the macOS branch) — the
        // remaining platforms (BSD & friends) get the gap verdict.
        var runner = new DiagnoseRunner(linux: false, windows: false, macos: false, seams: null, extraProbes: null);

        var report = await runner.RunAsync();

        Assert.False(string.IsNullOrWhiteSpace(report.Platform)); // the OS description stands in
        var section = Assert.Single(report.Sections);
        Assert.Equal("Platform support", section.Title);
        Assert.Contains("No power-source probes", section.Verdict);
        Assert.Contains("nothing can be diagnosed", section.Verdict);
        Assert.Empty(report.WouldPublishKeys);
        Assert.False(report.HasReadablePowerSource);
    }

    [Fact]
    public async Task RunAsync_MacOSPlatform_ComposesTheMacOSProbes()
    {
        // Ticket #111: the macOS composition — the root-gated SoC probe first, the
        // unprivileged whole-system power probe second (the #118 sensor's fact report).
        // The non-root case on a valid on-AC dump: powermetrics is remedy-reported (no
        // keys), the system-power source IS readable (#118 overrides #46 for it) — the
        // machine's real posture: one readable power source without elevation.
        var runner = new DiagnoseRunner(
            linux: false,
            windows: false,
            macos: true,
            seams: new DiagnoseSeams
            {
                RootAccess = new FakeRootAccessProbe(isRoot: false),
                ProcessRunner = new FakeProcessRunner(SystemPowerCollectorTests.IRegDump(
                    externalConnected: "Yes",
                    isCharging: "No",
                    systemPowerIn: "2695",
                    systemVoltageIn: "20030",
                    systemCurrentIn: "134")),
            },
            extraProbes: null);

        var report = await runner.RunAsync();

        Assert.Equal("macOS", report.Platform);
        Assert.Equal(
            ["macOS SoC power (powermetrics)", "Whole-system power (ioreg AppleSmartBattery)"],
            report.Sections.Select(section => section.Title));
        Assert.Equal(["system-0.system_power"], report.WouldPublishKeys);
        Assert.True(report.HasReadablePowerSource);
    }

    [Fact]
    public async Task RunAsync_ThrowingProbe_DegradesToAFailureSection()
    {
        using var fixture = BuildColonFreeFixture();
        var runner = new DiagnoseRunner(
            linux: true,
            windows: false,
            macos: false,
            seams: new DiagnoseSeams { Sysfs = fixture.Reader, Filesystem = new FakeDiagnoseFilesystem() },
            extraProbes: [new ThrowingProbe()]);

        var report = await runner.RunAsync(); // must not throw

        var degraded = report.Sections.Single(section => section.Title == "Throwing section");
        Assert.Contains("failed unexpectedly", degraded.Verdict);
        Assert.Contains("probe exploded on purpose", degraded.Verdict);
        // The real probes still ran and contributed.
        Assert.Equal(["motherboard-0.power1"], report.WouldPublishKeys);
    }

    [Fact]
    public async Task RunAsync_CanceledToken_Propagates()
    {
        using var fixture = BuildColonFreeFixture();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var runner = new DiagnoseRunner(
            linux: true,
            windows: false,
            macos: false,
            seams: new DiagnoseSeams { Sysfs = fixture.Reader, Filesystem = new FakeDiagnoseFilesystem() },
            extraProbes: null);

        // Shutdown is not a probe failure — cancellation propagates (pipeline-wide rule).
        await Assert.ThrowsAsync<OperationCanceledException>(() => runner.RunAsync(cts.Token));
    }

    [Fact]
    public async Task RunAsync_AggregatesKeys_SortedAndDeduplicated()
    {
        var runner = new DiagnoseRunner(
            linux: false,
            windows: false,
            macos: false,
            seams: null,
            extraProbes:
            [
                new StubProbe("B section", new DiagnoseSection("B section", "b",
                [new DiagnoseSource("src-b", DiagnoseSourceStatus.Readable, null, ["gpu-0.core_power", "cpu-0.package_power"])])),
                new StubProbe("A section", new DiagnoseSection("A section", "a",
                [new DiagnoseSource("src-a", DiagnoseSourceStatus.Readable, null, ["cpu-0.package_power"])])), // duplicate!
            ]);

        var report = await runner.RunAsync();

        Assert.Equal(["cpu-0.package_power", "gpu-0.core_power"], report.WouldPublishKeys);
    }

    [Fact]
    public async Task RunAsync_ProductionRunner_RendersOnTheCurrentMachine()
    {
        // Smoke: the production composition (real platform, real /sys, real seams) never
        // throws and always renders — the probes are read-only and defensive by contract.
        var report = await new DiagnoseRunner().RunAsync();

        Assert.False(string.IsNullOrWhiteSpace(report.Platform));
        Assert.NotEmpty(report.Sections);
        Assert.Equal(report.WouldPublishKeys.Count > 0, report.HasReadablePowerSource);
        Assert.Contains("power source diagnostics", DiagnoseFormatter.Format(report));
    }
}
