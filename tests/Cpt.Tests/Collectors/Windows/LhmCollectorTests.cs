using Cpt.Collectors.Windows;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.Tests.Collectors.Linux;
using Microsoft.Extensions.Logging;

namespace Cpt.Tests.Collectors.Windows;

/// <summary>
/// LHM collector (ticket #11; power-only cut, ticket #45) against fake
/// <see cref="IHardwareMonitor"/> snapshots — the power mapping table (hardware kind →
/// component group; temperature/fan/voltage sensors are no longer collected), the
/// stable-instance-index rules (read success must not shift keys), the graceful
/// degradation policy (unavailable monitor, missing/non-finite/negative values, failed
/// hardware refreshes — each logged once at Debug), the component toggles, the debug-once
/// logging policy, the PawnIO driver-health warning (ticket #53 — once per process at
/// Warning level, warn-only) and the WMI basic-system-info fallback (ticket #36 — once
/// per process at Information level when the monitor cannot open, never a sensor).
/// No real hardware (and no real WMI) is touched on any OS.
/// </summary>
public class LhmCollectorTests
{
    private static (LhmCollector Collector, CapturingLogger<LhmCollector> Logger) Create(
        IHardwareMonitor monitor,
        CollectorOptions? options = null,
        IWmiSystemInfo? wmiSystemInfo = null)
    {
        var logger = new CapturingLogger<LhmCollector>();
        // Default fake: WMI unavailable (null snapshot) — tests that do not exercise the
        // ticket #36 fallback keep the pre-fallback behavior (no extra log line).
        var collector = new LhmCollector(logger, options ?? new CollectorOptions(), monitor, wmiSystemInfo ?? new FakeWmiSystemInfo());
        return (collector, logger);
    }

    private static IReadOnlyList<(LogLevel Level, string Message)> DebugEntries(CapturingLogger<LhmCollector> logger) =>
        logger.Entries.Where(entry => entry.Level == LogLevel.Debug).ToList();

    private static IReadOnlyList<(LogLevel Level, string Message)> InfoEntries(CapturingLogger<LhmCollector> logger) =>
        logger.Entries.Where(entry => entry.Level == LogLevel.Information).ToList();

    private static IReadOnlyList<(LogLevel Level, string Message)> WarnEntries(CapturingLogger<LhmCollector> logger) =>
        logger.Entries.Where(entry => entry.Level == LogLevel.Warning).ToList();

    private static CollectorOptions WithDisabledGroups(params ComponentGroup[] groups)
    {
        var options = new CollectorOptions();
        foreach (var group in groups)
        {
            options.Components[group.ToKey()] = new ComponentToggleOptions { Enabled = false };
        }

        return options;
    }

    [Fact]
    public void Name_IsLhm()
    {
        var (collector, _) = Create(new FakeHardwareMonitor());
        Assert.Equal("lhm", collector.Name);
        Assert.Equal(LhmCollector.CollectorName, collector.Name);
    }

    [Fact]
    public async Task ReadAsync_FullSnapshot_MapsEveryPowerSensor()
    {
        // Deliberately unsorted input: the collector must sort by stable identifier.
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.SuperIO, "/lpc/nct6797d/0", "Nuvoton NCT6797D",
                HardwareFixture.Temperature("/lpc/nct6797d/0/temperature/0", "Temperature", 40.0),
                HardwareFixture.Fan("/lpc/nct6797d/0/fan/2", "System Fan #2", 900.0),
                HardwareFixture.Voltage("/lpc/nct6797d/0/voltage/0", "+12 V", 12.1),
                HardwareFixture.Power("/lpc/nct6797d/0/power/0", "Board Power", 18.0)),
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/intelcpu/0", "Intel Core i9-14900K",
                HardwareFixture.Temperature("/intelcpu/0/temperature/0", "CPU Package", 55.0),
                HardwareFixture.Power("/intelcpu/0/power/0", "CPU Package Power", 125.0),
                HardwareFixture.Voltage("/intelcpu/0/voltage/0", "CPU Core", 1.25)),
            HardwareFixture.Hardware(MonitorHardwareKind.Storage, "/nvme/0", "Samsung SSD 990 PRO",
                HardwareFixture.Temperature("/nvme/0/temperature/0", "Composite Temperature", 45.0)),
            HardwareFixture.Hardware(MonitorHardwareKind.Gpu, "/gpu-nvidia/0", "NVIDIA GeForce RTX 4090",
                HardwareFixture.Temperature("/gpu-nvidia/0/temperature/7", "GPU Hot Spot", 70.0),
                HardwareFixture.Power("/gpu-nvidia/0/power/0", "GPU Package", 250.0),
                HardwareFixture.Fan("/gpu-nvidia/0/fan/1", "GPU Fan", 1500.0),
                HardwareFixture.Voltage("/gpu-nvidia/0/voltage/0", "GPU Core Voltage", 1.05)),
            HardwareFixture.Hardware(MonitorHardwareKind.Motherboard, "/motherboard", "ASUS ROG STRIX",
                HardwareFixture.Temperature("/motherboard/temperature/0", "MB", 35.0)),
            HardwareFixture.Hardware(MonitorHardwareKind.Memory, "/memory/channelA-d", "Team Group DDR5",
                HardwareFixture.Temperature("/memory/channelA-d/temperature/0", "Temperature", 42.0)),
        ]);
        var (collector, logger) = Create(monitor);

        var sensors = await collector.ReadAsync();

        // Ticket #45: power sensors only. Temperature/fan/voltage sensors on every node
        // are ignored; the memory node (DIMM temperature) contributes nothing at all —
        // LHM has no memory power source. Instance order: ordinal by identifier; only
        // nodes contributing POWER sensors occupy a group index (Super I/O → motherboard).
        Assert.Equal(
            [
                "cpu-0.cpu_package_power",
                "gpu-0.gpu_package",
                "motherboard-0.board_power",
            ],
            sensors.Select(sensor => sensor.Key).Order(StringComparer.Ordinal));
        Assert.All(sensors, sensor => Assert.Equal(SensorType.Power, sensor.Type));

        // Spot-check the mapped attributes (group, type, unit, display name).
        var packagePower = Assert.Single(sensors, sensor => sensor.Key == "cpu-0.cpu_package_power");
        Assert.Equal(ComponentGroup.Cpu, packagePower.Component);
        Assert.Equal(SensorType.Power, packagePower.Type);
        Assert.Equal(125.0, packagePower.Value);
        Assert.Equal("W", packagePower.Unit);
        Assert.Equal("CPU Package Power", packagePower.Name);

        var gpuPower = Assert.Single(sensors, sensor => sensor.Key == "gpu-0.gpu_package");
        Assert.Equal(ComponentGroup.Gpu, gpuPower.Component);
        Assert.Equal(250.0, gpuPower.Value);

        // A Super I/O chip's power lands in the motherboard group.
        var boardPower = Assert.Single(sensors, sensor => sensor.Key == "motherboard-0.board_power");
        Assert.Equal(ComponentGroup.Motherboard, boardPower.Component);
        Assert.Equal(18.0, boardPower.Value);

        // The only Debug line: the enabled-but-absent storage group (its node exposes
        // temperature only — no power to collect).
        var messages = DebugEntries(logger).Select(entry => entry.Message).ToList();
        Assert.Single(messages, message => message.Contains("no storage sensors contributed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_MissingValue_KeepsInstanceIndicesStable()
    {
        // Two AMD CPUs; the first one's power sensor is unreadable this cycle (the
        // MSR/ECE-without-admin case). Its node must keep its index so the second CPU's
        // key does not shift — and recover without renaming anything.
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/amdcpu/0", "AMD Ryzen 9 7950X",
                HardwareFixture.Power("/amdcpu/0/power/0", "CPU Package Power", null)),
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/amdcpu/1", "AMD Ryzen 9 7950X",
                HardwareFixture.Power("/amdcpu/1/power/0", "CPU Package Power", 50.0)),
        ]);
        var (collector, logger) = Create(monitor);

        var firstCycle = await collector.ReadAsync();
        var sensor = Assert.Single(firstCycle);
        Assert.Equal("cpu-1.cpu_package_power", sensor.Key); // cpu-0 exists but reported nothing
        Assert.Equal(50.0, sensor.Value);

        // Cycle 2: the first CPU becomes readable — it reappears as cpu-0 (the key the
        // failed cycle reserved for it), the healthy one stays cpu-1.
        monitor.Hardware =
        [
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/amdcpu/0", "AMD Ryzen 9 7950X",
                HardwareFixture.Power("/amdcpu/0/power/0", "CPU Package Power", 55.0)),
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/amdcpu/1", "AMD Ryzen 9 7950X",
                HardwareFixture.Power("/amdcpu/1/power/0", "CPU Package Power", 51.0)),
        ];
        var secondCycle = await collector.ReadAsync();

        Assert.Equal(
            ["cpu-0.cpu_package_power", "cpu-1.cpu_package_power"],
            secondCycle.Select(sensor => sensor.Key).Order(StringComparer.Ordinal));
        Assert.Equal(55.0, Assert.Single(secondCycle, sensor => sensor.Key == "cpu-0.cpu_package_power").Value);
        Assert.Equal(51.0, Assert.Single(secondCycle, sensor => sensor.Key == "cpu-1.cpu_package_power").Value);

        // The first cycle's skip stays a single Debug line — no per-cycle spam. (The
        // snapshot has no gpu/motherboard/storage hardware either; those once-only
        // absence lines are covered by ReadAsync_AbsentGroups_LogOnceEach.)
        var messages = DebugEntries(logger).Select(entry => entry.Message).ToList();
        Assert.Single(messages, message => message.Contains("no value reported", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_AbsentGroups_LogOnceEach()
    {
        // Ticket #11: "log which sensors are unavailable and why" — an enabled group
        // with no power hardware behind it gets exactly one Debug line (the reason:
        // absent hardware), and repeated cycles add nothing. Ticket #45: the memory
        // group no longer exists (no power source), fans/voltages are gone too.
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/intelcpu/0", "Intel Core i9-14900K",
                HardwareFixture.Power("/intelcpu/0/power/0", "CPU Package Power", 55.0)),
        ]);
        var (collector, logger) = Create(monitor);

        Assert.Single(await collector.ReadAsync());
        Assert.Single(await collector.ReadAsync());

        var messages = DebugEntries(logger).Select(entry => entry.Message).ToList();
        foreach (var group in new[] { "gpu", "motherboard", "storage" })
        {
            Assert.Single(messages, message => message.Contains($"no {group} sensors contributed", StringComparison.Ordinal));
        }

        Assert.DoesNotContain(messages, message => message.Contains("no cpu sensors contributed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_MonitorUnavailable_ReturnsEmpty_AndLogsReasonOnce()
    {
        // The VM/non-admin case: the monitor cannot open (e.g. the sensor kernel driver
        // refuses to load). Graceful degradation: empty forever, one Debug line, no crash.
        var monitor = new FakeHardwareMonitor(openSucceeds: false, unavailableReason: "AccessException: driver load denied");
        var (collector, logger) = Create(monitor);

        for (var cycle = 0; cycle < 3; cycle++)
        {
            Assert.Empty(await collector.ReadAsync());
        }

        Assert.Equal(0, monitor.ReadCalls); // never reads an unopened monitor
        var entry = Assert.Single(DebugEntries(logger));
        Assert.Contains("driver load denied", entry.Message, StringComparison.Ordinal);
        Assert.Equal(LogLevel.Debug, entry.Level);
    }

    [Fact]
    public async Task ReadAsync_NoHardware_ReturnsEmpty_AndLogsOnce()
    {
        var monitor = new FakeHardwareMonitor(hardware: []);
        var (collector, logger) = Create(monitor);

        Assert.Empty(await collector.ReadAsync());
        Assert.Empty(await collector.ReadAsync());

        Assert.Single(DebugEntries(logger)); // "no supported hardware", once
    }

    [Fact]
    public async Task ReadAsync_MixedDegradation_ValidSensorsSurvive_EveryFailureLoggedOnce()
    {
        // The ticket's acceptance mix on one snapshot: a readable NVMe power sensor next
        // to an unreadable CPU power sensor (MSR/ECE without admin), a GPU whose refresh
        // failed, and absent motherboard hardware.
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/intelcpu/0", "Intel Core i9-14900K",
                HardwareFixture.Power("/intelcpu/0/power/0", "CPU Package Power", null)), // MSR/ECE needs admin
            HardwareFixture.FailedUpdate(MonitorHardwareKind.Gpu, "/gpu-nvidia/0", "NVIDIA GeForce RTX 4090"),
            HardwareFixture.Hardware(MonitorHardwareKind.Storage, "/nvme/0", "Samsung SSD 990 PRO",
                HardwareFixture.Power("/nvme/0/power/0", "Composite Power", 4.5)),
        ]);
        var (collector, logger) = Create(monitor);

        var firstCycle = await collector.ReadAsync();
        Assert.Equal(
            ["storage-0.composite_power"],
            firstCycle.Select(sensor => sensor.Key).Order(StringComparer.Ordinal));

        // Cycle 2: identical outcome, no repeated logging.
        Assert.Single(await collector.ReadAsync());

        var messages = DebugEntries(logger).Select(entry => entry.Message).ToList();
        Assert.Equal(3, messages.Count);
        Assert.Single(messages, message => message.Contains("CPU Package Power", StringComparison.Ordinal) && message.Contains("no value reported", StringComparison.Ordinal));
        Assert.Single(messages, message => message.Contains("failed to refresh", StringComparison.Ordinal) && message.Contains("/gpu-nvidia/0", StringComparison.Ordinal));
        Assert.Single(messages, message => message.Contains("no motherboard sensors contributed", StringComparison.Ordinal));

        // The failed-update GPU node still reserves its gpu index slot, and the CPU node
        // contributes structurally (its power sensor is merely unreadable this cycle) —
        // neither is reported as "absent hardware".
        Assert.DoesNotContain(messages, message => message.Contains("no gpu sensors contributed", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, message => message.Contains("no cpu sensors contributed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_GlitchValues_SkippedLogged()
    {
        // Ticket #45: every collected sensor is power — negative power is a glitch, and
        // the pre-cut temperature exception is gone. Temperature/fan/voltage sensors on
        // the snapshot are no longer collected AT ALL (no log, no sensor).
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/intelcpu/0", "Intel Core i9-14900K",
                HardwareFixture.Temperature("/intelcpu/0/temperature/0", "CPU Package", -12.0), // ignored now
                HardwareFixture.Power("/intelcpu/0/power/0", "CPU Package Power", -5.0),        // glitch
                HardwareFixture.Voltage("/intelcpu/0/voltage/0", "CPU Core", -1.2)),             // ignored now
            HardwareFixture.Hardware(MonitorHardwareKind.Gpu, "/gpu-nvidia/0", "NVIDIA GeForce RTX 4090",
                HardwareFixture.Temperature("/gpu-nvidia/0/temperature/7", "GPU Hot Spot", double.NaN), // ignored
                HardwareFixture.Power("/gpu-nvidia/0/power/0", "GPU Package", double.PositiveInfinity), // glitch
                HardwareFixture.Fan("/gpu-nvidia/0/fan/1", "GPU Fan", 0.0)),                     // ignored
        ]);
        var (collector, logger) = Create(monitor);

        var sensors = await collector.ReadAsync();

        Assert.Empty(sensors); // both power sensors glitched; everything else is not collected

        // Two glitch conditions logged once each + the two absent groups' once-only lines.
        var messages = DebugEntries(logger).Select(entry => entry.Message).ToList();
        Assert.Equal(4, messages.Count);
        Assert.Single(messages, message => message.Contains("negative power", StringComparison.Ordinal));
        Assert.Single(messages, message => message.Contains("non-finite", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, message => message.Contains("voltage", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, message => message.Contains("temperature", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, message => message.Contains("fan", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_RepeatedSensorNames_GetNumberedRoles()
    {
        // Two same-named power sensors on one Super I/O chip: repeated roles get
        // …0/…1 suffixes in identifier order (SensorKeys convention).
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.SuperIO, "/lpc/it8665e/0", "Nuviton NCT69XX",
                HardwareFixture.Power("/lpc/it8665e/0/power/1", "Power", 45.0),
                HardwareFixture.Power("/lpc/it8665e/0/power/0", "Power", 40.0)),
        ]);
        var (collector, logger) = Create(monitor);

        var sensors = await collector.ReadAsync();

        // Sorted by sensor identifier: …/power/0 first → power0.
        Assert.Equal(40.0, Assert.Single(sensors, sensor => sensor.Key == "motherboard-0.power0").Value);
        Assert.Equal(45.0, Assert.Single(sensors, sensor => sensor.Key == "motherboard-0.power1").Value);

        // No sensor was dropped for a role problem (only the absent groups report).
        var messages = DebugEntries(logger).Select(entry => entry.Message).ToList();
        Assert.DoesNotContain(messages, message => message.Contains("skipping", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_UnsanitizableNames_FallBackToKindSlug()
    {
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.Motherboard, "/motherboard", "ASUS ROG STRIX",
                HardwareFixture.Power("/motherboard/power/0", "???", 40.0),
                HardwareFixture.Power("/motherboard/power/1", string.Empty, 41.0)),
        ]);
        var (collector, logger) = Create(monitor);

        var sensors = await collector.ReadAsync();

        // Both names sanitize to nothing → kind-slug fallback ("power" post-#45); two
        // occurrences → numbered.
        Assert.Equal(
            ["motherboard-0.power0", "motherboard-0.power1"],
            sensors.Select(sensor => sensor.Key).Order(StringComparer.Ordinal));
        var messages = DebugEntries(logger).Select(entry => entry.Message).ToList();
        Assert.DoesNotContain(messages, message => message.Contains("skipping", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_ComponentToggles_FilterPerGroup()
    {
        var hardware = new List<MonitorHardware>
        {
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/intelcpu/0", "Intel Core i9-14900K",
                HardwareFixture.Power("/intelcpu/0/power/0", "CPU Package Power", 55.0)),
            HardwareFixture.Hardware(MonitorHardwareKind.Gpu, "/gpu-nvidia/0", "NVIDIA GeForce RTX 4090",
                HardwareFixture.Power("/gpu-nvidia/0/power/0", "GPU Power", 70.0),
                HardwareFixture.Fan("/gpu-nvidia/0/fan/1", "GPU Fan", 1500.0)), // ignored (ticket #45)
        };

        // cpu disabled: the cpu node vanishes, the gpu node keeps its own index.
        var (cpuOff, _) = Create(new FakeHardwareMonitor(hardware: hardware), WithDisabledGroups(ComponentGroup.Cpu));
        var cpuOffSensors = await cpuOff.ReadAsync();
        Assert.Equal(["gpu-0.gpu_power"], cpuOffSensors.Select(sensor => sensor.Key).Order(StringComparer.Ordinal));

        // gpu disabled: no gpu-* keys anywhere, other groups intact.
        var (gpuOff, _) = Create(new FakeHardwareMonitor(hardware: hardware), WithDisabledGroups(ComponentGroup.Gpu));
        var gpuOffSensors = await gpuOff.ReadAsync();
        Assert.Equal(["cpu-0.cpu_package_power"], gpuOffSensors.Select(sensor => sensor.Key).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(gpuOffSensors, sensor => sensor.Component == ComponentGroup.Gpu);
    }

    [Fact]
    public async Task ReadAsync_AllRelevantTogglesDisabled_DoesNotTouchTheMonitor()
    {
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/intelcpu/0", "Intel Core i9-14900K",
                HardwareFixture.Power("/intelcpu/0/power/0", "CPU Package Power", 55.0)),
        ]);
        var options = WithDisabledGroups(
            ComponentGroup.Cpu,
            ComponentGroup.Gpu,
            ComponentGroup.Motherboard,
            ComponentGroup.Storage);
        var (collector, logger) = Create(monitor, options);

        Assert.Empty(await collector.ReadAsync());

        Assert.Equal(0, monitor.OpenCalls); // the hardware API is never touched
        Assert.Empty(DebugEntries(logger));
    }

    [Fact]
    public async Task ReadAsync_CanceledToken_ThrowsOperationCanceled()
    {
        var (collector, _) = Create(new FakeHardwareMonitor());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => collector.ReadAsync(cts.Token));
    }

    // ---- PawnIO driver-health warning (ticket #53, F1) — via the fake seam, no LHM call.

    [Fact]
    public async Task ReadAsync_Ring0DriverAbsent_WarnsOnceWithInstallGuidance_AndNeverSuppresses()
    {
        // The maintainer's machine (ticket #53): PawnIO absent + CPU hardware present —
        // LHM zero-fills the CPU reads. Warn-only contract: exactly ONE Warning line per
        // process (two cycles here) carrying the install remedy, and the (fabricated)
        // sensors are still published — suppression is F2a/upstream territory, never here.
        var monitor = new FakeHardwareMonitor(
            hardware:
            [
                HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/amdcpu/0", "AMD Ryzen 7 5800X",
                    HardwareFixture.Power("/amdcpu/0/power/0", "CPU Package Power", 0.0)), // the fabricated read
            ],
            ring0DriverInstalled: false);
        var (collector, logger) = Create(monitor);

        Assert.Single(await collector.ReadAsync());
        Assert.Single(await collector.ReadAsync()); // second cycle: still no suppression, no repeat

        var warning = Assert.Single(WarnEntries(logger)); // once per process — and at Warning level
        Assert.Contains("PawnIO", warning.Message, StringComparison.Ordinal);
        Assert.Contains("0 W", warning.Message, StringComparison.Ordinal);
        Assert.Contains("https://pawnio.eu", warning.Message, StringComparison.Ordinal);
        Assert.Contains("install", warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("GUI", warning.Message, StringComparison.Ordinal); // the LHM-GUI prompt alternative
    }

    [Fact]
    public async Task ReadAsync_Ring0DriverPresent_DoesNotWarn()
    {
        // Installed → nothing to report, even with CPU hardware present.
        var monitor = new FakeHardwareMonitor(
            hardware:
            [
                HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/amdcpu/0", "AMD Ryzen 7 5800X",
                    HardwareFixture.Power("/amdcpu/0/power/0", "CPU Package Power", 58.0)),
            ],
            ring0DriverInstalled: true);
        var (collector, logger) = Create(monitor);

        Assert.Single(await collector.ReadAsync());
        Assert.Empty(WarnEntries(logger));
    }

    [Fact]
    public async Task ReadAsync_Ring0DriverUnknown_DoesNotWarn()
    {
        // null (the fake's default) = unknown/not-applicable (off-Windows, detection
        // failure): the collector must not warn on a guess — no false alarms.
        var monitor = new FakeHardwareMonitor(
            hardware:
            [
                HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/amdcpu/0", "AMD Ryzen 7 5800X",
                    HardwareFixture.Power("/amdcpu/0/power/0", "CPU Package Power", 58.0)),
            ]);
        var (collector, logger) = Create(monitor);

        await collector.ReadAsync();
        Assert.False(monitor.Ring0DriverInstalled.HasValue); // the test really injects "unknown"
        Assert.Empty(WarnEntries(logger));
    }

    [Fact]
    public async Task ReadAsync_Ring0DriverAbsent_CpuGroupDisabled_DoesNotWarn()
    {
        // The cpu group is off in the config: no CPU power is collected, so the missing
        // driver fabricates nothing CPT publishes — no warning.
        var monitor = new FakeHardwareMonitor(
            hardware:
            [
                HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/amdcpu/0", "AMD Ryzen 7 5800X",
                    HardwareFixture.Power("/amdcpu/0/power/0", "CPU Package Power", 0.0)),
                HardwareFixture.Hardware(MonitorHardwareKind.Gpu, "/gpu-nvidia/0", "NVIDIA GeForce RTX 4090",
                    HardwareFixture.Power("/gpu-nvidia/0/power/0", "GPU Package", 250.0)),
            ],
            ring0DriverInstalled: false);
        var (collector, logger) = Create(monitor, WithDisabledGroups(ComponentGroup.Cpu));

        await collector.ReadAsync();
        Assert.Empty(WarnEntries(logger));
    }

    [Fact]
    public async Task ReadAsync_Ring0DriverAbsent_NoCpuHardwarePresent_DoesNotWarn()
    {
        // Driver absent + cpu group enabled, but the snapshot carries no CPU node:
        // nothing CPU-side is read (or fabricated), so there is nothing to warn about.
        var monitor = new FakeHardwareMonitor(
            hardware:
            [
                HardwareFixture.Hardware(MonitorHardwareKind.Gpu, "/gpu-nvidia/0", "NVIDIA GeForce RTX 4090",
                    HardwareFixture.Power("/gpu-nvidia/0/power/0", "GPU Package", 250.0)),
            ],
            ring0DriverInstalled: false);
        var (collector, logger) = Create(monitor);

        await collector.ReadAsync();
        Assert.Empty(WarnEntries(logger));
    }

    [Fact]
    public async Task ReadAsync_Ring0DriverWarning_StaysOncePerProcess_AcrossDetectionFlips()
    {
        // Once per process: absent → warn; later cycles (driver installed, then absent
        // again) add nothing — the condition key stays deduplicated for the collector's
        // lifetime, and an "all clear" is never emitted either (the driver state is not
        // re-announced).
        var monitor = new FakeHardwareMonitor(
            hardware:
            [
                HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/amdcpu/0", "AMD Ryzen 7 5800X",
                    HardwareFixture.Power("/amdcpu/0/power/0", "CPU Package Power", 0.0)),
            ],
            ring0DriverInstalled: false);
        var (collector, logger) = Create(monitor);

        await collector.ReadAsync(); // absent → warns
        monitor.Ring0DriverInstalled = true;
        await collector.ReadAsync(); // installed → silent
        monitor.Ring0DriverInstalled = false;
        await collector.ReadAsync(); // absent again → still silent (dedup by condition key)

        Assert.Single(WarnEntries(logger));
    }

    // ---- Device-probe warnings (ticket #79) — via the fake seam, NO real driver access
    // on any OS (the production probe is exercised only by LhmHardwareMonitorTests'
    // contract tests). The fake's probe default is Unknown (fail-open), so every test
    // above is unaffected by the new warning path unless it injects an outcome.

    private static readonly MonitorHardware[] FabricatedCpuSnapshot =
    [
        HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/amdcpu/0", "AMD Ryzen 7 5800X",
            HardwareFixture.Power("/amdcpu/0/power/0", "CPU Package Power", 0.0)), // the fabricated read
    ];

    [Fact]
    public async Task ReadAsync_Ring0DeviceDenied_WarnsOnceWithElevationGuidance_AndNeverSuppresses()
    {
        // The #53 machine session's core case: the driver is installed (registry healthy)
        // and the device is present, but THIS process's token is denied (non-elevated).
        // Warn-only contract: exactly ONE Warning line per process (two cycles) carrying
        // the elevation remedy + the README link, and the (fabricated) sensors are still
        // published — suppression is F2a/upstream territory, never here.
        var monitor = new FakeHardwareMonitor(
            hardware: FabricatedCpuSnapshot,
            ring0DriverInstalled: true,
            ring0DeviceAccess: Ring0DeviceAccess.Denied);
        var (collector, logger) = Create(monitor);

        Assert.Single(await collector.ReadAsync()); // never suppressed — warn-only
        Assert.Single(await collector.ReadAsync()); // second cycle: still no repeat

        var warning = Assert.Single(WarnEntries(logger)); // once per process — Warning level
        Assert.Contains("access denied", warning.Message, StringComparison.Ordinal);
        Assert.Contains("0 W", warning.Message, StringComparison.Ordinal);
        Assert.Contains("elevated", warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("administrator", warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("GPU power is unaffected", warning.Message, StringComparison.Ordinal);
        Assert.Contains(
            "https://github.com/fassnacht/computer-power-tracker#windows-cpu-power-sensors-need-the-pawnio-driver",
            warning.Message,
            StringComparison.Ordinal);
        // The causes stay separate: no install guidance (that is F1's, for registry-absent).
        Assert.DoesNotContain("not installed", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadAsync_Ring0DeviceDenied_RegistryUnknown_StillWarns()
    {
        // The registry check failed (null = unknown): the probe's Denied outcome is
        // actionable on its own — the device EXISTS and this token is denied, whatever
        // the registry says (ticket #79: the gate is "installed/unknown", != false).
        var monitor = new FakeHardwareMonitor(
            hardware: FabricatedCpuSnapshot,
            ring0DriverInstalled: null,
            ring0DeviceAccess: Ring0DeviceAccess.Denied);
        var (collector, logger) = Create(monitor);

        await collector.ReadAsync();

        Assert.False(monitor.Ring0DriverInstalled.HasValue); // the test really injects "unknown"
        var warning = Assert.Single(WarnEntries(logger));
        Assert.Contains("access denied", warning.Message, StringComparison.Ordinal);
        Assert.Contains("elevated", warning.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadAsync_Ring0DeviceDenied_RegistryAbsent_F1WarningOnly_NoContradiction()
    {
        // The interaction the ticket calls out: registry says definitively absent → F1 owns
        // the warning (install guidance). The new warning's gate is F1's exact complement
        // (installed/unknown) — it must not fire and contradict F1's advice, and the probe
        // is not even consulted (the registry gate returns first).
        var monitor = new FakeHardwareMonitor(
            hardware: FabricatedCpuSnapshot,
            ring0DriverInstalled: false,
            ring0DeviceAccess: Ring0DeviceAccess.Denied);
        var (collector, logger) = Create(monitor);

        await collector.ReadAsync();

        var warning = Assert.Single(WarnEntries(logger)); // exactly one — F1's
        Assert.Contains("not installed", warning.Message, StringComparison.Ordinal);
        Assert.Contains("https://pawnio.eu", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("access denied", warning.Message, StringComparison.Ordinal);
        Assert.Equal(0, monitor.ProbeCalls); // the registry-absent case returns before the probe
    }

    [Fact]
    public async Task ReadAsync_Ring0DeviceDenied_CpuGroupDisabled_DoesNotWarn()
    {
        // Same cpu scoping as F1: the cpu group is off → no CPU power is collected → the
        // denied device fabricates nothing CPT publishes. The probe is not consulted.
        var monitor = new FakeHardwareMonitor(
            hardware:
            [
                HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/amdcpu/0", "AMD Ryzen 7 5800X",
                    HardwareFixture.Power("/amdcpu/0/power/0", "CPU Package Power", 0.0)),
                HardwareFixture.Hardware(MonitorHardwareKind.Gpu, "/gpu-nvidia/0", "NVIDIA GeForce RTX 4090",
                    HardwareFixture.Power("/gpu-nvidia/0/power/0", "GPU Package", 250.0)),
            ],
            ring0DriverInstalled: true,
            ring0DeviceAccess: Ring0DeviceAccess.Denied);
        var (collector, logger) = Create(monitor, WithDisabledGroups(ComponentGroup.Cpu));

        Assert.Single(await collector.ReadAsync()); // the gpu sensor is still collected
        Assert.Empty(WarnEntries(logger));
        Assert.Equal(0, monitor.ProbeCalls);
    }

    [Fact]
    public async Task ReadAsync_Ring0DeviceDenied_NoCpuHardware_DoesNotWarn_AndDoesNotProbe()
    {
        // gpu-only snapshot: nothing CPU-side is read (or fabricated), so the denied device
        // has no published consequence to explain (F1's scoping philosophy). The probe is
        // not consulted — a warning that could fire decides whether the device is touched.
        var monitor = new FakeHardwareMonitor(
            hardware:
            [
                HardwareFixture.Hardware(MonitorHardwareKind.Gpu, "/gpu-nvidia/0", "NVIDIA GeForce RTX 4090",
                    HardwareFixture.Power("/gpu-nvidia/0/power/0", "GPU Package", 250.0)),
            ],
            ring0DriverInstalled: true,
            ring0DeviceAccess: Ring0DeviceAccess.Denied);
        var (collector, logger) = Create(monitor);

        Assert.Single(await collector.ReadAsync());
        Assert.Empty(WarnEntries(logger));
        Assert.Equal(0, monitor.ProbeCalls);
    }

    [Fact]
    public async Task ReadAsync_Ring0DeviceAbsentDespiteInstalled_WarnsOnceWithNotLoadedGuidance()
    {
        // The design-option case (ticket #79): registry says installed, the device probe
        // says NO device — registered but not loaded/stopped/blocked (the #53 session's
        // "no *pawnio* service yet device loaded" mystery shows these states are not
        // self-evident). Cause-specific wording: neither the install guidance (F1's) nor
        // the elevation guidance (Denied's). Warn-only: the sensors are still published.
        var monitor = new FakeHardwareMonitor(
            hardware: FabricatedCpuSnapshot,
            ring0DriverInstalled: true,
            ring0DeviceAccess: Ring0DeviceAccess.Absent);
        var (collector, logger) = Create(monitor);

        Assert.Single(await collector.ReadAsync()); // never suppressed — warn-only
        Assert.Single(await collector.ReadAsync()); // second cycle: still no repeat

        var warning = Assert.Single(WarnEntries(logger));
        Assert.Contains("registered as installed", warning.Message, StringComparison.Ordinal);
        Assert.Contains("not present", warning.Message, StringComparison.Ordinal);
        Assert.Contains("not loaded", warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("0 W", warning.Message, StringComparison.Ordinal);
        Assert.Contains("GPU power is unaffected", warning.Message, StringComparison.Ordinal);
        // The causes stay separate: not the elevation case, not the install guidance.
        Assert.DoesNotContain("access denied", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("elevated", warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pawnio.eu", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadAsync_Ring0DeviceAbsent_RegistryUnknown_DoesNotWarn()
    {
        // Deliberate fail-open ruling (ticket #79): the cause-specific wording claims
        // "registered as installed" — a claim that needs the POSITIVE registry signal
        // (true). With the registry unknown there is no "should be there" to contradict:
        // silence (F1's philosophy: never warn on an unknown detection). The probe IS
        // consulted (the registry gate passes) — the warning is withheld on purpose.
        var monitor = new FakeHardwareMonitor(
            hardware: FabricatedCpuSnapshot,
            ring0DriverInstalled: null,
            ring0DeviceAccess: Ring0DeviceAccess.Absent);
        var (collector, logger) = Create(monitor);

        await collector.ReadAsync();

        Assert.Equal(1, monitor.ProbeCalls); // consulted...
        Assert.Empty(WarnEntries(logger)); // ...but no positive "registered" premise → silence
    }

    [Fact]
    public async Task ReadAsync_Ring0DeviceAbsent_RegistryAbsent_F1WarningOnly()
    {
        // Registry definitively absent → F1 owns it (install guidance); the not-loaded
        // warning's "registered as installed" premise is false. No double warning, and
        // the probe is not consulted (the registry gate returns first).
        var monitor = new FakeHardwareMonitor(
            hardware: FabricatedCpuSnapshot,
            ring0DriverInstalled: false,
            ring0DeviceAccess: Ring0DeviceAccess.Absent);
        var (collector, logger) = Create(monitor);

        await collector.ReadAsync();

        var warning = Assert.Single(WarnEntries(logger)); // exactly one — F1's
        Assert.Contains("not installed", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("not loaded", warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, monitor.ProbeCalls);
    }

    [Fact]
    public async Task ReadAsync_Ring0DeviceAccessible_DoesNotWarn()
    {
        // The device opens for this process — whatever the registry says: real readings,
        // silence (the healthy elevated case, and the healthy non-elevated case on systems
        // whose device SD does not filter the token).
        var (installed, installedLogger) = Create(new FakeHardwareMonitor(
            hardware: FabricatedCpuSnapshot,
            ring0DriverInstalled: true,
            ring0DeviceAccess: Ring0DeviceAccess.Accessible));
        Assert.Single(await installed.ReadAsync());
        Assert.Empty(WarnEntries(installedLogger));

        var (unknown, unknownLogger) = Create(new FakeHardwareMonitor(
            hardware: FabricatedCpuSnapshot,
            ring0DriverInstalled: null,
            ring0DeviceAccess: Ring0DeviceAccess.Accessible));
        Assert.Single(await unknown.ReadAsync());
        Assert.Empty(WarnEntries(unknownLogger));
    }

    [Fact]
    public async Task ReadAsync_Ring0DeviceProbeIndeterminate_DoesNotWarn()
    {
        // Fail-open (ticket #79): Unknown (indeterminate — any other Win32 error or probe
        // failure) and NotApplicable (the production monitor's off-Windows outcome) never
        // warn, even with a healthy registry: a wrong elevation warning is worse than
        // silence. This also pins the non-Windows behavior at the collector level — the
        // production seam reports NotApplicable off-Windows, zero behavior change.
        var (unknown, unknownLogger) = Create(new FakeHardwareMonitor(
            hardware: FabricatedCpuSnapshot,
            ring0DriverInstalled: true,
            ring0DeviceAccess: Ring0DeviceAccess.Unknown));
        await unknown.ReadAsync();
        Assert.Empty(WarnEntries(unknownLogger));

        var (notApplicable, notApplicableLogger) = Create(new FakeHardwareMonitor(
            hardware: FabricatedCpuSnapshot,
            ring0DriverInstalled: true,
            ring0DeviceAccess: Ring0DeviceAccess.NotApplicable));
        await notApplicable.ReadAsync();
        Assert.Empty(WarnEntries(notApplicableLogger));
    }

    [Fact]
    public async Task ReadAsync_Ring0DeviceWarning_StaysOncePerProcess_AcrossFlips()
    {
        // Once per process per cause (mirror of F1's flip test): denied → warn; the
        // registry flips (true → null → true) and the probe flips (Denied → Accessible →
        // Denied) across cycles — the condition keys stay deduplicated for the
        // collector's lifetime. (The production monitor caches its probe, so the probe
        // flips are a fake-only device — the point is the collector-side dedup, not the
        // probe's stability; see LhmHardwareMonitorTests for that contract.)
        var monitor = new FakeHardwareMonitor(
            hardware: FabricatedCpuSnapshot,
            ring0DriverInstalled: true,
            ring0DeviceAccess: Ring0DeviceAccess.Denied);
        var (collector, logger) = Create(monitor);

        await collector.ReadAsync(); // denied → warns
        monitor.Ring0DriverInstalled = null;
        await collector.ReadAsync(); // registry unknown → still denied → dedup (same key)
        monitor.DeviceAccess = Ring0DeviceAccess.Accessible;
        await collector.ReadAsync(); // accessible → silent
        monitor.DeviceAccess = Ring0DeviceAccess.Denied;
        await collector.ReadAsync(); // denied again → still silent (dedup by condition key)
        monitor.Ring0DriverInstalled = true;
        await collector.ReadAsync(); // registry healthy again → still silent

        Assert.Single(WarnEntries(logger));
    }

    // ---- WMI fallback for basic system info (ticket #36) — via the fake seam, no WMI call.

    [Fact]
    public async Task ReadAsync_MonitorUnavailable_LogsWmiFallbackSystemInfoOnce()
    {
        // The ticket's core scenario: the LHM driver stack cannot load (VM/locked-down),
        // so the collector would hand the operator nothing — the fallback answers with
        // the basic identity from WMI instead. One Information line per process (two
        // cycles) carrying the monitor's reason + CPU model + OS name, and NO sensors:
        // the fallback never enters the key space, so it cannot collide with the LHM
        // collector's keys (acceptance criterion).
        var monitor = new FakeHardwareMonitor(openSucceeds: false, unavailableReason: "AccessException: driver load denied");
        var wmi = new FakeWmiSystemInfo(new WmiSystemInfoSnapshot("AMD Ryzen 7 5800X", "Microsoft Windows 11 Pro"));
        var (collector, logger) = Create(monitor, wmiSystemInfo: wmi);

        Assert.Empty(await collector.ReadAsync());
        Assert.Empty(await collector.ReadAsync());

        var info = Assert.Single(InfoEntries(logger)); // once per process — visible at the default log level
        Assert.Contains("driver load denied", info.Message, StringComparison.Ordinal);
        Assert.Contains("AMD Ryzen 7 5800X", info.Message, StringComparison.Ordinal);
        Assert.Contains("Microsoft Windows 11 Pro", info.Message, StringComparison.Ordinal);
        Assert.Equal(1, wmi.ReadCalls); // queried once — identity is static, a WMI failure is persistent
    }

    [Fact]
    public async Task ReadAsync_MonitorUnavailable_WmiUnavailable_DegradesSilently()
    {
        // Graceful degradation when WMI itself is inaccessible (the seam's null): the
        // fallback adds NOTHING — not a line, not a fabricated value. The Debug
        // lhm:unavailable line remains the only report (its assertions live in
        // ReadAsync_MonitorUnavailable_ReturnsEmpty_AndLogsReasonOnce).
        var monitor = new FakeHardwareMonitor(openSucceeds: false, unavailableReason: "AccessException: driver load denied");
        var wmi = new FakeWmiSystemInfo(); // null = WMI unavailable
        var (collector, logger) = Create(monitor, wmiSystemInfo: wmi);

        Assert.Empty(await collector.ReadAsync());
        Assert.Empty(await collector.ReadAsync());

        Assert.Empty(InfoEntries(logger));
        Assert.Empty(WarnEntries(logger));
        Assert.Equal(1, wmi.ReadCalls); // the failed query is not retried per cycle
    }

    [Fact]
    public async Task ReadAsync_MonitorUnavailable_PartialSystemInfo_LogsOnlyWhatWmiReported()
    {
        // A partially reported identity logs the reported parts — and never the missing
        // ones (the never-fabricate invariant applies to identity too).
        var (cpuOnly, cpuOnlyLogger) = Create(
            new FakeHardwareMonitor(openSucceeds: false),
            wmiSystemInfo: new FakeWmiSystemInfo(new WmiSystemInfoSnapshot("Intel Core i9-14900K", null)));
        Assert.Empty(await cpuOnly.ReadAsync());
        var cpuOnlyInfo = Assert.Single(InfoEntries(cpuOnlyLogger));
        Assert.Contains("Intel Core i9-14900K", cpuOnlyInfo.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("operating system", cpuOnlyInfo.Message, StringComparison.Ordinal);

        var (osOnly, osOnlyLogger) = Create(
            new FakeHardwareMonitor(openSucceeds: false),
            wmiSystemInfo: new FakeWmiSystemInfo(new WmiSystemInfoSnapshot(null, "Microsoft Windows 11 Pro")));
        Assert.Empty(await osOnly.ReadAsync());
        var osOnlyInfo = Assert.Single(InfoEntries(osOnlyLogger));
        Assert.Contains("Microsoft Windows 11 Pro", osOnlyInfo.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("CPU", osOnlyInfo.Message, StringComparison.Ordinal);

        // Neither piece usable (empty/whitespace — a misbehaving source): nothing at all.
        var (empty, emptyLogger) = Create(
            new FakeHardwareMonitor(openSucceeds: false),
            wmiSystemInfo: new FakeWmiSystemInfo(new WmiSystemInfoSnapshot(string.Empty, "   ")));
        Assert.Empty(await empty.ReadAsync());
        Assert.Empty(InfoEntries(emptyLogger));
    }

    [Fact]
    public async Task ReadAsync_MonitorAvailable_NeverQueriesWmi()
    {
        // Fallback NOT parallel (ticket #36): WMI is consulted ONLY when the LHM
        // monitor cannot open — with the monitor working, the fallback stays out.
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/intelcpu/0", "Intel Core i9-14900K",
                HardwareFixture.Power("/intelcpu/0/power/0", "CPU Package Power", 55.0)),
        ]);
        var wmi = new FakeWmiSystemInfo(new WmiSystemInfoSnapshot("AMD Ryzen 7 5800X", "Microsoft Windows 11 Pro"));
        var (collector, logger) = Create(monitor, wmiSystemInfo: wmi);

        Assert.Single(await collector.ReadAsync());

        Assert.Equal(0, wmi.ReadCalls);
        Assert.Empty(InfoEntries(logger));
    }

    [Fact]
    public async Task ReadAsync_AllRelevantTogglesDisabled_FallbackNeverRuns()
    {
        // Level-1 toggles gate everything: with no relevant group enabled the collector
        // does not even open the monitor — so the WMI fallback is never consulted either.
        var monitor = new FakeHardwareMonitor(openSucceeds: false);
        var wmi = new FakeWmiSystemInfo(new WmiSystemInfoSnapshot("AMD Ryzen 7 5800X", "Microsoft Windows 11 Pro"));
        var options = WithDisabledGroups(
            ComponentGroup.Cpu,
            ComponentGroup.Gpu,
            ComponentGroup.Motherboard,
            ComponentGroup.Storage);
        var (collector, logger) = Create(monitor, options, wmi);

        Assert.Empty(await collector.ReadAsync());

        Assert.Equal(0, monitor.OpenCalls);
        Assert.Equal(0, wmi.ReadCalls);
        Assert.Empty(InfoEntries(logger));
        Assert.Empty(DebugEntries(logger));
    }

    [Fact]
    public async Task Dispose_ClosesTheMonitor_AndReadsAfterDisposeAreEmpty()
    {
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/intelcpu/0", "Intel Core i9-14900K",
                HardwareFixture.Power("/intelcpu/0/power/0", "CPU Package Power", 55.0)),
        ]);
        var (collector, _) = Create(monitor);

        Assert.Single(await collector.ReadAsync());
        collector.Dispose();
        collector.Dispose(); // idempotent

        Assert.Equal(1, monitor.CloseCalls);
        Assert.Empty(await collector.ReadAsync());
        Assert.Equal(1, monitor.OpenCalls); // never re-opened after dispose
    }
}
