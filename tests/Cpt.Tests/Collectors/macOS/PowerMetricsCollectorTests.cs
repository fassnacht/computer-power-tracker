using Cpt.Collectors.macOS;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.Tests.Collectors.Linux;
using Microsoft.Extensions.Logging;

namespace Cpt.Tests.Collectors.macOS;

/// <summary>
/// macOS powermetrics collector (ticket #12) against a fake process runner and a fake root
/// probe (never a real powermetrics, never real privileges): the root gate (one Warning
/// per process when not elevated — the #77/#79/#80 pattern, zero sensors, no fabricated
/// values), the elevated read path (powermetrics invocation + output parsing: mW/W units,
/// header/ANE/poweravg lines ignored, first-match-per-label), the component toggles
/// (level-1-first: no probe/run when both groups are off), the value validation
/// (negative = glitch, 0 W = legitimate idle), the debug-once degradation policy and the
/// probe-once-per-process memo.
/// </summary>
public class PowerMetricsCollectorTests
{
    /// <summary>A representative root-run powermetrics output (the #12 spike shape):
    /// headers, an ANE line and a poweravg summary line the parser must ignore, plus the
    /// two power lines it must find (2500 mW → 2.5 W, 750 mW → 0.75 W).</summary>
    private const string SampleStdout =
        "powermetrics sampling for 1000 ms...\n" +
        "\n" +
        "**** Processor power ****\n" +
        "CPU poweravg: 2400 mW\n" +
        "CPU power: 2500 mW\n" +
        "ANE power: 120 mW\n" +
        "\n" +
        "**** GPU power ****\n" +
        "GPU power: 750 mW\n";

    private static (PowerMetricsCollector Collector, CapturingLogger<PowerMetricsCollector> Logger, FakeRootAccessProbe Root) Create(
        bool isRoot = true,
        string? stdout = SampleStdout,
        CollectorOptions? options = null,
        FakeProcessRunner? runner = null)
    {
        var logger = new CapturingLogger<PowerMetricsCollector>();
        var root = new FakeRootAccessProbe(isRoot);
        var collector = new PowerMetricsCollector(logger, options ?? new CollectorOptions(), runner ?? new FakeProcessRunner(stdout), root);
        return (collector, logger, root);
    }

    private static IReadOnlyList<(LogLevel Level, string Message)> WarnEntries(CapturingLogger<PowerMetricsCollector> logger) =>
        logger.Entries.Where(entry => entry.Level == LogLevel.Warning).ToList();

    private static IReadOnlyList<(LogLevel Level, string Message)> DebugEntries(CapturingLogger<PowerMetricsCollector> logger) =>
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
    public async Task ReadAsync_NotRoot_EmitsNothing_OneWarningOnce_ProbedOnce_NoProcessRun()
    {
        // The elevation case (the #77/#79/#80 pattern, macOS shape): powermetrics is
        // root-gated (spike-verified: "must be invoked as the superuser"), so a
        // non-elevated run warns ONCE per process with the cause + remedy, emits zero
        // sensors (never fabricated — #53), never runs the tool, and probes the token
        // only once (fixed for the process lifetime — the #79 rationale).
        var runner = new FakeProcessRunner(stdout: null);
        var (collector, logger, root) = Create(isRoot: false, runner: runner);

        Assert.Empty(await collector.ReadAsync());
        Assert.Empty(await collector.ReadAsync()); // second cycle: deduped, no re-probe

        var warnings = WarnEntries(logger);
        var warning = Assert.Single(warnings);
        Assert.Contains("root", warning.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("sudo", warning.Message, StringComparison.OrdinalIgnoreCase);
        // Ticket #118: the warning names the unprivileged whole-system sensor — the
        // elevation gap applies to the cpu/gpu sensors ONLY.
        Assert.Contains("system-0.system_power", warning.Message, StringComparison.Ordinal);
        Assert.Empty(DebugEntries(logger));
        Assert.Equal(1, root.CallCount);
        Assert.Empty(runner.Calls); // the tool is never spawned on a non-root machine
    }

    [Fact]
    public async Task ReadAsync_Root_EmitsCpuAndGpuSensors_StableKeysValuesNames()
    {
        var (collector, _, _) = Create();

        var sensors = await collector.ReadAsync();

        Assert.Equal(2, sensors.Count);

        var cpu = sensors[0];
        Assert.Equal("cpu-0.cpu_power", cpu.Key); // one SoC: index 0; role = sanitized tool label
        Assert.Equal(ComponentGroup.Cpu, cpu.Component);
        Assert.Equal(SensorType.Power, cpu.Type);
        Assert.Equal(2.5, cpu.Value, precision: 9); // 2500 mW → W
        Assert.Equal("W", cpu.Unit);
        Assert.Equal("CPU Power", cpu.Name);

        var gpu = sensors[1];
        Assert.Equal("gpu-0.gpu_power", gpu.Key);
        Assert.Equal(ComponentGroup.Gpu, gpu.Component);
        Assert.Equal(SensorType.Power, gpu.Type);
        Assert.Equal(0.75, gpu.Value, precision: 9); // 750 mW → W
        Assert.Equal("GPU Power", gpu.Name);
    }

    [Fact]
    public async Task ReadAsync_Root_WattSuffix_AcceptedDefensively()
    {
        // The tool reports mW; a W-suffixed reading is accepted defensively (the parser
        // lives in one place — see ParseOutput) instead of silently dropping the sensor.
        var (collector, _, _) = Create(stdout: "CPU power: 1.5 W\nGPU power: 0.25 W\n");

        var sensors = await collector.ReadAsync();

        Assert.Equal(2, sensors.Count);
        Assert.Equal(1.5, sensors[0].Value, precision: 9);
        Assert.Equal(0.25, sensors[1].Value, precision: 9);
    }

    [Fact]
    public async Task ReadAsync_Root_ZeroWatts_IsPublished()
    {
        // A 0 W reading is legitimate (idle SoC) — the collector publishes it; the
        // plausibility guard (#78) is a downstream concern, never a collector filter.
        var (collector, logger, _) = Create(stdout: "CPU power: 0 mW\nGPU power: 0 mW\n");

        var sensors = await collector.ReadAsync();

        Assert.Equal(2, sensors.Count);
        Assert.Equal(0.0, sensors[0].Value);
        Assert.Equal(0.0, sensors[1].Value);
        Assert.Empty(DebugEntries(logger));
    }

    [Fact]
    public async Task ReadAsync_Root_ToolUnavailable_DebugOnce_NoSensors()
    {
        // Root but the tool could not be run (missing/broken install, failure, timeout —
        // the runner returns null for all of them): the gpu:nvidia-unavailable pattern —
        // one Debug line per process, zero sensors, no spam.
        var (collector, logger, _) = Create(isRoot: true, stdout: null);

        Assert.Empty(await collector.ReadAsync());
        Assert.Empty(await collector.ReadAsync());

        var debug = DebugEntries(logger);
        var entry = Assert.Single(debug);
        Assert.Contains("powermetrics", entry.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(LogLevel.Debug, entry.Level);
    }

    [Fact]
    public async Task ReadAsync_Root_MissingGpuLine_OnlyCpuEmitted_DebugOnce()
    {
        var (collector, logger, _) = Create(stdout: "**** Processor power ****\nCPU power: 300 mW\n");

        var sensors = await collector.ReadAsync();

        var cpu = Assert.Single(sensors);
        Assert.Equal("cpu-0.cpu_power", cpu.Key);
        Assert.Equal(0.3, cpu.Value, precision: 9);

        var debug = DebugEntries(logger);
        var entry = Assert.Single(debug);
        Assert.Contains("gpu", entry.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadAsync_Root_MissingCpuLine_OnlyGpuEmitted()
    {
        var (collector, _, _) = Create(stdout: "**** GPU power ****\nGPU power: 120 mW\n");

        var sensors = await collector.ReadAsync();

        var gpu = Assert.Single(sensors);
        Assert.Equal("gpu-0.gpu_power", gpu.Key);
        Assert.Equal(0.12, gpu.Value, precision: 9);
    }

    [Fact]
    public async Task ReadAsync_UnknownUnit_Skipped_NeverGuessed()
    {
        // An unrecognized unit suffix is a skip (debug-once), never a guess (#53: no
        // fabricated values — the unit decides the scaling, and an unknown unit has none).
        var (collector, logger, _) = Create(stdout: "CPU power: 281 μW\nGPU power: 56 mW\n");

        var sensors = await collector.ReadAsync();

        var gpu = Assert.Single(sensors);
        Assert.Equal("gpu-0.gpu_power", gpu.Key);
        Assert.NotEmpty(DebugEntries(logger));
    }

    [Fact]
    public async Task ReadAsync_CpuToggleOff_OnlyGpuSensor_NoCpuDiagnostics()
    {
        // Level-1 toggle: the disabled group's sensor is not emitted — and its absence in
        // the output is NOT diagnosed either (the toggle gate runs before the parse logs).
        var (collector, logger, _) = Create(stdout: "GPU power: 750 mW\n", options: WithDisabledGroups(ComponentGroup.Cpu));

        var sensors = await collector.ReadAsync();

        var gpu = Assert.Single(sensors);
        Assert.Equal("gpu-0.gpu_power", gpu.Key);
        Assert.Empty(DebugEntries(logger)); // no "no-cpu-reading" line — cpu is off, not broken
        Assert.Empty(WarnEntries(logger));
    }

    [Fact]
    public async Task ReadAsync_GpuToggleOff_OnlyCpuSensor()
    {
        var (collector, _, _) = Create(options: WithDisabledGroups(ComponentGroup.Gpu));

        var sensors = await collector.ReadAsync();

        var cpu = Assert.Single(sensors);
        Assert.Equal("cpu-0.cpu_power", cpu.Key);
    }

    [Fact]
    public async Task ReadAsync_BothTogglesOff_Empty_WithoutProbingOrRunning()
    {
        // Level-1-first policy (the GpuCollector pattern): with no relevant group enabled
        // there is nothing to collect — the root probe and the tool are never touched.
        var runner = new FakeProcessRunner(stdout: SampleStdout);
        var (collector, logger, root) = Create(runner: runner, options: WithDisabledGroups(ComponentGroup.Cpu, ComponentGroup.Gpu));

        Assert.Empty(await collector.ReadAsync());

        Assert.Equal(0, root.CallCount);
        Assert.Empty(runner.Calls);
        Assert.Empty(logger.Entries); // no diagnostics at all — a disabled group is a decision
    }

    [Fact]
    public async Task ReadAsync_NegativeValue_Skipped_DebugOnce()
    {
        // Power draw cannot be negative (ticket #45): a negative reading is a glitch —
        // skipped with a debug-once line, never zero-filled (#53).
        var (collector, logger, _) = Create(stdout: "CPU power: -500 mW\nGPU power: -1 mW\n");

        Assert.Empty(await collector.ReadAsync());

        var debug = DebugEntries(logger);
        Assert.Equal(2, debug.Count); // one per label
        Assert.All(debug, entry => Assert.Contains("negative", entry.Message, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ReadAsync_Root_InvokesPowerMetrics_WithExpectedArguments()
    {
        // One call per cycle (the nvidia-smi pattern): the tool, both power samplers, a
        // single 1 s sample, and a hard timeout.
        var runner = new FakeProcessRunner(stdout: SampleStdout);
        var (collector, _, _) = Create(runner: runner);

        await collector.ReadAsync();

        var call = Assert.Single(runner.Calls);
        Assert.Equal("powermetrics", call.FileName);
        Assert.Equal(
            new[] { "--samplers", "cpu_power,gpu_power", "-n", "1", "-i", "1000" },
            call.Arguments);
        Assert.Equal(TimeSpan.FromSeconds(10), call.Timeout);
    }

    [Fact]
    public async Task ReadAsync_CanceledToken_Propagates()
    {
        // Shutdown is not a failure (the IProcessRunner contract): cancellation propagates
        // like everywhere else in the sampling pipeline — before anything is touched.
        var (collector, _, _) = Create(isRoot: false);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => collector.ReadAsync(cts.Token));
    }
}
