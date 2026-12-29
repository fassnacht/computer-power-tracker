using Cpt.Collectors.Windows;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.Host;
using Cpt.Tests.Collectors.Linux;
using Cpt.Tests.Collectors.Windows;
using Microsoft.Extensions.Logging;

namespace Cpt.Tests.Sampling;

/// <summary>
/// Ticket #78 (F2a) at the loop level: the plausibility guard's wiring into the
/// sampling worker — the warning reaches the log through the real cycle (with the
/// #19 dedup posture), warn-only publishing is pinned (the zeros stay in the cycle
/// output), incomplete collections (#42) keep the guard transparent through the real
/// loop, and the #53 machine-proven failure class (LHM zero-filled reads) is pinned
/// end-to-end at the host level: <see cref="FakeHardwareMonitor.ZeroFillReads"/> →
/// <see cref="LhmCollector"/> (0.0 passes value validation — fabricated and genuine
/// zeros are indistinguishable) → the guard warns at K.
/// </summary>
public class SamplingWorkerPlausibilityGuardTests
{
    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(50);

    // Ticket #88: the publish config that restores the PRE-#88 visibility posture (the
    // cycle table carries every collected sensor): the raw UNALIASED hardware sensors
    // are OFF by default now, and the warn-only pins below assert the zeros STAY in the
    // table — so they opt the raw sensors back in explicitly.
    private static PublishOptions PublishRaw() => new() { Hardware = true };

    [Fact]
    public async Task ExecuteAsync_AllZeroGroup_WarnsOnce_AndKeepsValuesPublishing()
    {
        // The #53 failure shape at the loop level: a cpu group whose sensors ALL read
        // exactly 0.0 W. The guard warns once (cycle 3 = K; cycle 4 is a suppressed
        // repeat); WARN-ONLY v1 — the zeros stay in the cycle output (published, not
        // suppressed). The full warning wording is pinned verbatim (the ticket's
        // hedged-philosophy requirements: suspect, never definitive; both #53 causes;
        // the warn-only clause).
        var collector = new StubSensorCollector("stub",
            SamplingTestDoubles.Sensor("cpu-0.cpu_package_power", ComponentGroup.Cpu, SensorType.Power, 0.0, "CPU Package Power"),
            SamplingTestDoubles.Sensor("cpu-0.core_1_smu", ComponentGroup.Cpu, SensorType.Power, 0.0, "Core 1 SMU"));
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([collector], Period, logger, publishOptions: PublishRaw());

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => collector.ReadCount >= 4,
            because: "cycles 3-4 must run: the warning lands at cycle 3 (K) and cycle 4 must not add a second one");
        await worker.StopAsync(CancellationToken.None);

        var warnings = logger.Entries
            .Where(e => e.Level == LogLevel.Warning && e.Message.Contains("suspect zero-filled readings", StringComparison.Ordinal))
            .ToList();
        var warning = Assert.Single(warnings); // warn-once across cycles (K+1: the episode is active but suppressed)
        Assert.Equal(
            "Power group 'cpu': all 2 published sensor(s) read exactly 0.0 W for 3 consecutive sampling cycles " +
            "— suspect zero-filled readings, not measured 0 W: a failed hardware read can surface as 0 W instead of failing. " +
            "Possible causes: the PawnIO ring0 driver is not installed (CPU-side reads — install from https://pawnio.eu, see the README) " +
            "or this process runs non-elevated (the driver device denies non-admin access — run as administrator). " +
            "The readings keep being published (warn-only — no suppression).",
            warning.Message);

        // Warn-only: the fabricated zeros are still in the cycle table (not suppressed).
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Information && e.Message.Contains("cpu-0.cpu_package_power", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAsync_IncompleteCollection_GuardStaysTransparent()
    {
        // #42 semantics at the loop level: a failing collector makes EVERY cycle
        // incomplete — the guard is fully transparent (no evidence, no state change),
        // so the all-zero readings never trigger a warning while the collection keeps
        // failing. The #19 collector-failure warning is unaffected (independent gate).
        var zeros = new StubSensorCollector("zeros",
            SamplingTestDoubles.Sensor("cpu-0.cpu_package_power", ComponentGroup.Cpu, SensorType.Power, 0.0, "CPU Package Power"),
            SamplingTestDoubles.Sensor("cpu-0.core_1_smu", ComponentGroup.Cpu, SensorType.Power, 0.0, "Core 1 SMU"));
        var failing = new StubSensorCollector("failing", _ => throw new InvalidOperationException("sensor bus exploded"));
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([zeros, failing], Period, logger);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => zeros.ReadCount >= 5,
            because: "5 all-zero cycles must run — the guard would have warned at cycle 3 (K) on a complete collection");
        await worker.StopAsync(CancellationToken.None);

        Assert.DoesNotContain(logger.Entries, e =>
            e.Level == LogLevel.Warning && e.Message.Contains("suspect zero-filled readings", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning && e.Message.Contains("sensor bus exploded", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAsync_ZeroFilledLhmReads_GuardWarns()
    {
        // The machine-proven #53 failure class end-to-end at the host level: the LHM
        // seam zero-fills every CPU power reading (absent PawnIO driver / device that
        // denies the non-elevated token), the collector publishes the fabricated 0.0 W
        // (0.0 passes value validation — indistinguishable from a genuine zero), and
        // the guard warns at K. Grounding shapes: package + core SMU sensors (the
        // Zen 2/3 machine's surface); real values from the #53 elevated run.
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/amdcpu/0", "AMD Ryzen 7 5800X",
                HardwareFixture.Power("/amdcpu/0/power/0", "CPU Package Power", 35.35),
                HardwareFixture.Power("/amdcpu/0/power/1", "Core Power", 1.46)),
        ], zeroFillReads: true);
        var collector = new LhmCollector(
            new CapturingLogger<LhmCollector>(),
            new CollectorOptions(),
            monitor,
            new FakeWmiSystemInfo());
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([collector], Period, logger, publishOptions: PublishRaw());

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => monitor.ReadCalls >= 4,
            because: "cycles 3-4 must run: the warning lands at cycle 3 (K)");
        await worker.StopAsync(CancellationToken.None);

        var warnings = logger.Entries
            .Where(e => e.Level == LogLevel.Warning && e.Message.Contains("suspect zero-filled readings", StringComparison.Ordinal))
            .ToList();
        var warning = Assert.Single(warnings);
        Assert.Contains("Power group 'cpu'", warning.Message, StringComparison.Ordinal);
        Assert.Contains("all 2 published sensor(s)", warning.Message, StringComparison.Ordinal);

        // The fabricated zeros reached the cycle table — warn-only, nothing suppressed.
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Information && e.Message.Contains("cpu-0.cpu_package_power", StringComparison.Ordinal));
    }
}
