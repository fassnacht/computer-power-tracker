using Cpt.Collectors.Windows;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.Tests.Collectors.Linux;
using Microsoft.Extensions.Logging;

namespace Cpt.Tests.Collectors.Windows;

/// <summary>
/// LHM collector (ticket #11) against fake <see cref="IHardwareMonitor"/> snapshots —
/// the mapping table (hardware kind + sensor kind → component group/key/role), the
/// stable-instance-index rules (read success must not shift keys), the graceful
/// degradation policy (unavailable monitor, missing/non-finite/negative values, failed
/// hardware refreshes — each logged once at Debug), the component toggles and the
/// debug-once logging policy. No real hardware is touched on any OS.
/// </summary>
public class LhmCollectorTests
{
    private static (LhmCollector Collector, CapturingLogger<LhmCollector> Logger) Create(
        IHardwareMonitor monitor,
        CollectorOptions? options = null)
    {
        var logger = new CapturingLogger<LhmCollector>();
        var collector = new LhmCollector(logger, options ?? new CollectorOptions(), monitor);
        return (collector, logger);
    }

    private static IReadOnlyList<(LogLevel Level, string Message)> DebugEntries(CapturingLogger<LhmCollector> logger) =>
        logger.Entries.Where(entry => entry.Level == LogLevel.Debug).ToList();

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
    public async Task ReadAsync_FullSnapshot_MapsEveryComponentGroup()
    {
        // Deliberately unsorted input: the collector must sort by stable identifier.
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.SuperIO, "/lpc/nct6797d/0", "Nuvoton NCT6797D",
                HardwareFixture.Temperature("/lpc/nct6797d/0/temperature/0", "Temperature", 40.0),
                HardwareFixture.Fan("/lpc/nct6797d/0/fan/2", "System Fan #2", 900.0),
                HardwareFixture.Voltage("/lpc/nct6797d/0/voltage/0", "+12 V", 12.1)),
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

        // Instance order (ordinal by identifier): /gpu-nvidia/0, /intelcpu/0,
        // /lpc/nct6797d/0, /memory/channelA-d, /motherboard, /nvme/0. Per group, only
        // contributing nodes occupy an index: motherboard = SuperIO(0) + mainboard(1);
        // fans = GPU(0) + SuperIO(1); voltages = GPU(0) + CPU(1) + SuperIO(2).
        Assert.Equal(
            [
                "cpu-0.cpu_package",
                "cpu-0.cpu_package_power",
                "fans-0.gpu_fan",
                "fans-1.system_fan_2",
                "gpu-0.gpu_hot_spot",
                "gpu-0.gpu_package",
                "memory-0.temperature",
                "motherboard-0.temperature",
                "motherboard-1.mb",
                "storage-0.composite_temperature",
                "voltages-0.gpu_core_voltage",
                "voltages-1.cpu_core",
                "voltages-2.12_v",
            ],
            sensors.Select(sensor => sensor.Key).Order(StringComparer.Ordinal));

        // Spot-check the mapped attributes (group, type, unit, display name).
        var package = Assert.Single(sensors, sensor => sensor.Key == "cpu-0.cpu_package");
        Assert.Equal(ComponentGroup.Cpu, package.Component);
        Assert.Equal(SensorType.Temperature, package.Type);
        Assert.Equal(55.0, package.Value);
        Assert.Equal("°C", package.Unit);
        Assert.Equal("CPU Package", package.Name);

        var packagePower = Assert.Single(sensors, sensor => sensor.Key == "cpu-0.cpu_package_power");
        Assert.Equal(SensorType.Power, packagePower.Type);
        Assert.Equal(125.0, packagePower.Value);
        Assert.Equal("W", packagePower.Unit);

        var gpuFan = Assert.Single(sensors, sensor => sensor.Key == "fans-0.gpu_fan");
        Assert.Equal(ComponentGroup.Fans, gpuFan.Component); // fans are cross-component (hwmon precedent)
        Assert.Equal(SensorType.Fan, gpuFan.Type);
        Assert.Equal(1500.0, gpuFan.Value);
        Assert.Equal("RPM", gpuFan.Unit);

        var rail = Assert.Single(sensors, sensor => sensor.Key == "voltages-2.12_v");
        Assert.Equal(ComponentGroup.Voltages, rail.Component);
        Assert.Equal(SensorType.Voltage, rail.Type);
        Assert.Equal(12.1, rail.Value);
        Assert.Equal("V", rail.Unit);

        // A Super I/O chip's temperature lands in the motherboard group; its instance
        // index counts only motherboard-contributing nodes.
        var superIoTemp = Assert.Single(sensors, sensor => sensor.Key == "motherboard-0.temperature");
        Assert.Equal(ComponentGroup.Motherboard, superIoTemp.Component);
        Assert.Equal(40.0, superIoTemp.Value);

        Assert.Empty(DebugEntries(logger)); // healthy snapshot: nothing to report
    }

    [Fact]
    public async Task ReadAsync_MissingValue_KeepsInstanceIndicesStable()
    {
        // Two AMD CPUs; the first one's power-adjacent temperature is unreadable this
        // cycle (the MSR/ECE-without-admin case). Its node must keep its index so the
        // second CPU's key does not shift — and recover without renaming anything.
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/amdcpu/0", "AMD Ryzen 9 7950X",
                HardwareFixture.Temperature("/amdcpu/0/temperature/0", "CPU Package", null)),
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/amdcpu/1", "AMD Ryzen 9 7950X",
                HardwareFixture.Temperature("/amdcpu/1/temperature/0", "CPU Package", 50.0)),
        ]);
        var (collector, logger) = Create(monitor);

        var firstCycle = await collector.ReadAsync();
        var sensor = Assert.Single(firstCycle);
        Assert.Equal("cpu-1.cpu_package", sensor.Key); // cpu-0 exists but reported nothing
        Assert.Equal(50.0, sensor.Value);

        // Cycle 2: the first CPU becomes readable — it reappears as cpu-0 (the key the
        // failed cycle reserved for it), the healthy one stays cpu-1.
        monitor.Hardware =
        [
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/amdcpu/0", "AMD Ryzen 9 7950X",
                HardwareFixture.Temperature("/amdcpu/0/temperature/0", "CPU Package", 55.0)),
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/amdcpu/1", "AMD Ryzen 9 7950X",
                HardwareFixture.Temperature("/amdcpu/1/temperature/0", "CPU Package", 51.0)),
        ];
        var secondCycle = await collector.ReadAsync();

        Assert.Equal(
            ["cpu-0.cpu_package", "cpu-1.cpu_package"],
            secondCycle.Select(sensor => sensor.Key).Order(StringComparer.Ordinal));
        Assert.Equal(55.0, Assert.Single(secondCycle, sensor => sensor.Key == "cpu-0.cpu_package").Value);
        Assert.Equal(51.0, Assert.Single(secondCycle, sensor => sensor.Key == "cpu-1.cpu_package").Value);

        // The first cycle's skip stays a single Debug line — no per-cycle spam. (The
        // snapshot has no gpu/motherboard/memory/storage hardware either; those
        // once-only absence lines are covered by ReadAsync_AbsentGroups_LogOnceEach.)
        var messages = DebugEntries(logger).Select(entry => entry.Message).ToList();
        Assert.Single(messages, message => message.Contains("no value reported", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_AbsentGroups_LogOnceEach()
    {
        // Ticket #11: "log which sensors are unavailable and why" — an enabled group
        // with no hardware behind it gets exactly one Debug line (the reason: absent
        // hardware), and repeated cycles add nothing.
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/intelcpu/0", "Intel Core i9-14900K",
                HardwareFixture.Temperature("/intelcpu/0/temperature/0", "CPU Package", 55.0)),
        ]);
        var (collector, logger) = Create(monitor);

        Assert.Single(await collector.ReadAsync());
        Assert.Single(await collector.ReadAsync());

        var messages = DebugEntries(logger).Select(entry => entry.Message).ToList();
        foreach (var group in new[] { "gpu", "motherboard", "memory", "storage" })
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
        // The ticket's acceptance mix on one snapshot: a readable CPU temperature next
        // to an unreadable CPU power sensor, a GPU whose refresh failed, absent
        // motherboard/memory hardware, and healthy storage.
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/intelcpu/0", "Intel Core i9-14900K",
                HardwareFixture.Temperature("/intelcpu/0/temperature/0", "CPU Package", 55.0),
                HardwareFixture.Power("/intelcpu/0/power/0", "CPU Package Power", null)), // MSR/ECE needs admin
            HardwareFixture.FailedUpdate(MonitorHardwareKind.Gpu, "/gpu-nvidia/0", "NVIDIA GeForce RTX 4090"),
            HardwareFixture.Hardware(MonitorHardwareKind.Storage, "/nvme/0", "Samsung SSD 990 PRO",
                HardwareFixture.Temperature("/nvme/0/temperature/0", "Composite Temperature", 45.0)),
        ]);
        var (collector, logger) = Create(monitor);

        var firstCycle = await collector.ReadAsync();
        Assert.Equal(
            ["cpu-0.cpu_package", "storage-0.composite_temperature"],
            firstCycle.Select(sensor => sensor.Key).Order(StringComparer.Ordinal));

        // Cycle 2: identical outcome, no repeated logging.
        Assert.Equal(2, (await collector.ReadAsync()).Count);

        var messages = DebugEntries(logger).Select(entry => entry.Message).ToList();
        Assert.Equal(4, messages.Count);
        Assert.Single(messages, message => message.Contains("CPU Package Power", StringComparison.Ordinal) && message.Contains("no value reported", StringComparison.Ordinal));
        Assert.Single(messages, message => message.Contains("failed to refresh", StringComparison.Ordinal) && message.Contains("/gpu-nvidia/0", StringComparison.Ordinal));
        Assert.Single(messages, message => message.Contains("no motherboard sensors contributed", StringComparison.Ordinal));
        Assert.Single(messages, message => message.Contains("no memory sensors contributed", StringComparison.Ordinal));

        // The failed-update GPU node still reserves its gpu index slot, so it is NOT
        // reported as "absent hardware" — the update-failure line already explains it.
        Assert.DoesNotContain(messages, message => message.Contains("no gpu sensors contributed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadAsync_GlitchValues_SkippedLogged_TemperaturesMayBeNegative()
    {
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/intelcpu/0", "Intel Core i9-14900K",
                HardwareFixture.Temperature("/intelcpu/0/temperature/0", "CPU Package", -12.0), // cold region: legit
                HardwareFixture.Power("/intelcpu/0/power/0", "CPU Package Power", -5.0),        // glitch
                HardwareFixture.Voltage("/intelcpu/0/voltage/0", "CPU Core", -1.2)),             // glitch
            HardwareFixture.Hardware(MonitorHardwareKind.Gpu, "/gpu-nvidia/0", "NVIDIA GeForce RTX 4090",
                HardwareFixture.Temperature("/gpu-nvidia/0/temperature/7", "GPU Hot Spot", double.NaN),
                HardwareFixture.Power("/gpu-nvidia/0/power/0", "GPU Package", double.PositiveInfinity),
                HardwareFixture.Fan("/gpu-nvidia/0/fan/1", "GPU Fan", 0.0)), // zero is valid (fan stopped)
        ]);
        var (collector, logger) = Create(monitor);

        var sensors = await collector.ReadAsync();

        Assert.Equal(
            ["cpu-0.cpu_package", "fans-0.gpu_fan"],
            sensors.Select(sensor => sensor.Key).Order(StringComparer.Ordinal));
        Assert.Equal(-12.0, Assert.Single(sensors, sensor => sensor.Key == "cpu-0.cpu_package").Value);
        Assert.Equal(0.0, Assert.Single(sensors, sensor => sensor.Key == "fans-0.gpu_fan").Value);

        // Four glitch conditions, each logged exactly once (the snapshot's absent
        // motherboard/memory/storage groups add their own once-only lines).
        var messages = DebugEntries(logger).Select(entry => entry.Message).ToList();
        Assert.Single(messages, message => message.Contains("negative power", StringComparison.Ordinal));
        Assert.Single(messages, message => message.Contains("negative voltage", StringComparison.Ordinal));
        Assert.Equal(2, messages.Count(message => message.Contains("non-finite", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ReadAsync_RepeatedSensorNames_GetNumberedRoles()
    {
        // Two same-named temperature sensors on one Super I/O chip: repeated roles get
        // …0/…1 suffixes in identifier order (SensorKeys convention).
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.SuperIO, "/lpc/it8665e/0", "Nuviton NCT69XX",
                HardwareFixture.Temperature("/lpc/it8665e/0/temperature/1", "Temperature", 45.0),
                HardwareFixture.Temperature("/lpc/it8665e/0/temperature/0", "Temperature", 40.0)),
        ]);
        var (collector, logger) = Create(monitor);

        var sensors = await collector.ReadAsync();

        // Sorted by sensor identifier: …/temperature/0 first → temperature0.
        Assert.Equal(40.0, Assert.Single(sensors, sensor => sensor.Key == "motherboard-0.temperature0").Value);
        Assert.Equal(45.0, Assert.Single(sensors, sensor => sensor.Key == "motherboard-0.temperature1").Value);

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
                HardwareFixture.Temperature("/motherboard/temperature/0", "???", 40.0),
                HardwareFixture.Temperature("/motherboard/temperature/1", string.Empty, 41.0)),
        ]);
        var (collector, logger) = Create(monitor);

        var sensors = await collector.ReadAsync();

        // Both names sanitize to nothing → kind-slug fallback; two occurrences → numbered.
        Assert.Equal(
            ["motherboard-0.temperature0", "motherboard-0.temperature1"],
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
                HardwareFixture.Temperature("/intelcpu/0/temperature/0", "CPU Package", 55.0)),
            HardwareFixture.Hardware(MonitorHardwareKind.Gpu, "/gpu-nvidia/0", "NVIDIA GeForce RTX 4090",
                HardwareFixture.Temperature("/gpu-nvidia/0/temperature/7", "GPU Hot Spot", 70.0),
                HardwareFixture.Fan("/gpu-nvidia/0/fan/1", "GPU Fan", 1500.0)),
        };

        // cpu disabled: the cpu node vanishes, the gpu node keeps its own index.
        var (cpuOff, _) = Create(new FakeHardwareMonitor(hardware: hardware), WithDisabledGroups(ComponentGroup.Cpu));
        var cpuOffSensors = await cpuOff.ReadAsync();
        Assert.Equal(["fans-0.gpu_fan", "gpu-0.gpu_hot_spot"], cpuOffSensors.Select(sensor => sensor.Key).Order(StringComparer.Ordinal));

        // fans disabled: no fans-* keys anywhere, other groups intact.
        var (fansOff, _) = Create(new FakeHardwareMonitor(hardware: hardware), WithDisabledGroups(ComponentGroup.Fans));
        var fansOffSensors = await fansOff.ReadAsync();
        Assert.Equal(["cpu-0.cpu_package", "gpu-0.gpu_hot_spot"], fansOffSensors.Select(sensor => sensor.Key).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(fansOffSensors, sensor => sensor.Component == ComponentGroup.Fans);

        // voltages disabled on a voltage-only snapshot: nothing left to collect.
        var (voltagesOff, _) = Create(
            new FakeHardwareMonitor(hardware:
            [
                HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/intelcpu/0", "Intel Core i9-14900K",
                    HardwareFixture.Voltage("/intelcpu/0/voltage/0", "CPU Core", 1.25)),
            ]),
            WithDisabledGroups(ComponentGroup.Voltages));
        Assert.Empty(await voltagesOff.ReadAsync());
    }

    [Fact]
    public async Task ReadAsync_AllRelevantTogglesDisabled_DoesNotTouchTheMonitor()
    {
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/intelcpu/0", "Intel Core i9-14900K",
                HardwareFixture.Temperature("/intelcpu/0/temperature/0", "CPU Package", 55.0)),
        ]);
        var options = WithDisabledGroups(
            ComponentGroup.Cpu,
            ComponentGroup.Gpu,
            ComponentGroup.Motherboard,
            ComponentGroup.Memory,
            ComponentGroup.Storage,
            ComponentGroup.Fans,
            ComponentGroup.Voltages);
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

    [Fact]
    public async Task Dispose_ClosesTheMonitor_AndReadsAfterDisposeAreEmpty()
    {
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/intelcpu/0", "Intel Core i9-14900K",
                HardwareFixture.Temperature("/intelcpu/0/temperature/0", "CPU Package", 55.0)),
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
