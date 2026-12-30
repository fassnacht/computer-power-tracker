using System.Globalization;
using Cpt.Collectors.Linux;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Microsoft.Extensions.Logging;

namespace Cpt.Collectors.macOS;

/// <summary>
/// macOS SoC POWER sensors via <c>powermetrics</c> (ticket #12) — the macOS analogue of
/// RAPL (Linux, ticket #3) and LHM (Windows, ticket #11): CPU power and GPU power, the two
/// power quantities the tool reports for the SoC (its man page: "estimated power consumed
/// by various SoC subsystems, such as CPU, GPU, ANE (Apple Neural Engine)").
/// <para>
/// <b>Root gate — the #77/#79/#80 elevation pattern, macOS shape:</b> powermetrics must be
/// invoked as the superuser — spike-verified on the #12 target hardware (MacBookAir10,1,
/// macOS 27): a non-root run exits 1 with "powermetrics must be invoked as the
/// superuser" and empty stdout. The collector therefore probes root status once per
/// process (<see cref="IRootAccessProbe"/> — the token is fixed, the #79 rationale: probe
/// once, cache, never re-probe); when not root it emits ZERO sensors and one Warning per
/// process with the cause and the remedy — never a fabricated value (#53 discipline). When
/// root, it runs the tool once per sampling cycle (the nvidia-smi pattern, ticket #3) and
/// parses the CPU/GPU power lines.
/// </para>
/// <para>
/// <b>Battery/power-supply sensors — the #118 update:</b> the #12 spike concluded that
/// battery telemetry would stay out (the #46 product decision, "the product does not
/// collect power-supply sensors"). Ticket #118 OVERRIDES #46 for one source: the
/// whole-system power sensor <c>system-0.system_power</c> (battery discharge / wall
/// input) — collected by the sibling <see cref="SystemPowerCollector"/> from the
/// unprivileged ioreg facts (NO root needed; this collector's elevation gate does not
/// cover it), with the #53 validation the spike had conditioned on for
/// <c>PowerTelemetryData.SystemPowerIn</c>. Battery sensors beyond that computation
/// remain out of scope. ANE power lines are still ignored here (no component group for
/// ANE; inventing one would expand the contract surface for a subsystem the product does
/// not model). <c>--show-extra-power-info</c> is never requested — the tool itself
/// documents it as "unsupported power info (may change between releases)".
/// </para>
/// <para>
/// <b>Keys:</b> one Apple Silicon SoC → the instance index is always 0 (stable by
/// construction — there is nothing to enumerate). Roles sanitize the tool's own labels
/// (the LHM convention): "CPU power" → <c>cpu-0.cpu_power</c>, "GPU power" →
/// <c>gpu-0.gpu_power</c>. Values convert mW → W (the tool's reported unit; a W suffix is
/// accepted defensively).
/// </para>
/// <para>
/// <b>Resilience:</b> every run goes through <see cref="IProcessRunner"/> (never throws;
/// the seam is shared with the Linux GPU collector — the LhmCollector precedent for
/// reusing Linux-namespace infrastructure across platforms). Degradation is debug-once
/// per persistent condition (DebugOnceLogger/WarningOnceLogger pattern): tool unavailable
/// (missing/failed/timed out — while root), a missing CPU or GPU reading in the output,
/// and an invalid value (negative — power draw cannot be negative, ticket #45; the
/// parser's number style already rejects non-finite text, so the finite check is pure
/// defense). A 0 W reading is legitimate (idle SoC) and IS published — the plausibility
/// guard (#78) is a downstream concern. The <c>collector.components.cpu</c> /
/// <c>.gpu</c> toggles are respected (config is read once at startup); with neither
/// group enabled the tool is never run.
/// </para>
/// <para>
/// <b>Thread safety:</b> <see cref="ReadAsync"/> assumes sequential callers — the host's
/// single sampling loop drives all collectors (review n5). All per-cycle state is
/// method-local; only the root-status memo and the once-loggers' dedup sets carry state
/// (the once-loggers lock internally).
/// </para>
/// </summary>
public sealed class PowerMetricsCollector : ISensorCollector
{
    /// <summary>Stable collector name.</summary>
    public const string CollectorName = "powermetrics";

    private const string PowerMetricsExecutable = "powermetrics";

    /// <summary>
    /// One sample per cycle: both power samplers with a 1 s sample window (<c>-i 1000</c>
    /// ms — the tool's default is 5 s, too slow for the default 10 s sampling interval).
    /// The samplers are always requested together (the tool emits one output block per
    /// run); emission is filtered per component toggle instead.
    /// </summary>
    private static readonly IReadOnlyList<string> PowerMetricsArguments =
    [
        "--samplers", "cpu_power,gpu_power",
        "-n", "1",
        "-i", "1000",
    ];

    private static readonly TimeSpan PowerMetricsTimeout = TimeSpan.FromSeconds(10);

    private readonly DebugOnceLogger _debugOnce;
    private readonly WarningOnceLogger _warningOnce;
    private readonly CollectorOptions _options;
    private readonly IProcessRunner _processRunner;
    private readonly IRootAccessProbe _rootAccess;

    /// <summary>
    /// Memoized root status (the process token is fixed — probed once per process, the
    /// #79 rationale; the memo also keeps a non-root machine from probing every cycle).
    /// <c>null</c> = not yet probed. No lock: sequential callers only (the host's single
    /// sampling loop — the same posture as the LhmCollector's fallback memo).
    /// </summary>
    private bool? _isRoot;

    /// <param name="logger">Collector diagnostics (debug/warning-once policy; see class remarks).</param>
    /// <param name="options">Config snapshot; the <c>cpu</c> and <c>gpu</c> component toggles are consulted.</param>
    /// <param name="processRunner">Process seam for powermetrics (tests inject a fake; never spawns in unit tests).</param>
    /// <param name="rootAccess">Root-status seam (tests inject a fake; production is the OS-gated <see cref="RootAccessProbe"/>).</param>
    public PowerMetricsCollector(
        ILogger<PowerMetricsCollector> logger,
        CollectorOptions options,
        IProcessRunner processRunner,
        IRootAccessProbe rootAccess)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(processRunner);
        ArgumentNullException.ThrowIfNull(rootAccess);

        _debugOnce = new DebugOnceLogger(logger);
        _warningOnce = new WarningOnceLogger(logger);
        _options = options;
        _processRunner = processRunner;
        _rootAccess = rootAccess;
    }

    /// <inheritdoc />
    public string Name => CollectorName;

    /// <inheritdoc />
    public async Task<IReadOnlyList<SensorSample>> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Level-1 toggles first: with neither relevant group enabled there is nothing to
        // collect — do not even probe root or run the tool.
        var cpuEnabled = ComponentToggles.IsEnabled(_options, ComponentGroup.Cpu);
        var gpuEnabled = ComponentToggles.IsEnabled(_options, ComponentGroup.Gpu);
        if (!cpuEnabled && !gpuEnabled)
        {
            return [];
        }

        if (!IsRootCached())
        {
            // The elevation case (the #77/#79/#80 pattern, macOS shape): powermetrics is
            // root-gated — one Warning per process with the cause + the remedy, zero
            // cpu/gpu sensors, never a fabricated value (#53). Warn-only by design: there
            // is no unprivileged fallback for the SoC sensors. (The whole-system power
            // sensor is the exception — #118: SystemPowerCollector reads the unprivileged
            // ioreg facts and needs NO elevation, so the message says so.)
            _warningOnce.Log(
                "powermetrics:not-root",
                "powermetrics: this process is not running as root — macOS CPU/GPU power sensors require it (powermetrics exits with \"must be invoked as the superuser\" for non-root processes). CPU/GPU power will not be collected: run computer-power-tracker elevated (e.g. with sudo); the root LaunchDaemon service (#113) is unaffected — see docs/service-installation.md. The whole-system power sensor (system-0.system_power) is NOT affected — it reads unprivileged ioreg sources (#118). Details: https://github.com/fassnacht/computer-power-tracker#macos-cpgpu-power-sensors-need-root");
            return [];
        }

        var stdout = await _processRunner
            .RunAsync(PowerMetricsExecutable, PowerMetricsArguments, PowerMetricsTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (stdout is null)
        {
            // Root but the tool could not be run (missing/broken install, failure,
            // timeout): the gpu:nvidia-unavailable pattern — one Debug line, no sensors,
            // no spam.
            _debugOnce.Log(
                "powermetrics:unavailable",
                "powermetrics: the tool could not be run (not installed, failed, timed out or exited non-zero) — no macOS CPU/GPU power sensors this cycle.");
            return [];
        }

        var readings = ParseOutput(stdout);
        var sensors = new List<SensorSample>(2);

        if (cpuEnabled)
        {
            if (readings.CpuWatts is not { } cpuWatts)
            {
                _debugOnce.Log(
                    "powermetrics:no-cpu-reading",
                    "powermetrics: no CPU power reading in the tool output — skipping the cpu sensor.");
            }
            else if (ValidatePower(cpuWatts, "CPU"))
            {
                sensors.Add(BuildSensor(ComponentGroup.Cpu, "cpu_power", "CPU Power", cpuWatts));
            }
        }

        if (gpuEnabled)
        {
            if (readings.GpuWatts is not { } gpuWatts)
            {
                _debugOnce.Log(
                    "powermetrics:no-gpu-reading",
                    "powermetrics: no GPU power reading in the tool output — skipping the gpu sensor.");
            }
            else if (ValidatePower(gpuWatts, "GPU"))
            {
                sensors.Add(BuildSensor(ComponentGroup.Gpu, "gpu_power", "GPU Power", gpuWatts));
            }
        }

        return sensors;
    }

    /// <summary>
    /// Root status, probed once per process (the token is fixed — the #79 rationale: no
    /// re-probing; the memo keeps a non-root machine from probing every cycle). The seam
    /// never throws (its contract), so no defense is needed here.
    /// </summary>
    private bool IsRootCached()
    {
        if (_isRoot is not { } isRoot)
        {
            isRoot = _rootAccess.IsRoot();
            _isRoot = isRoot;
        }

        return isRoot;
    }

    /// <summary>
    /// Parses one powermetrics run's output: the first <c>CPU power: …</c> /
    /// <c>GPU power: …</c> line per label wins (a single-sample run emits each at most
    /// once). The match is deliberately permissive — leading/trailing text and label case
    /// can vary between tool releases, and the exact shape awaits the maintainer's root
    /// validation (the #12 spike comment records why it could not be captured here);
    /// everything that matches nothing is ignored: section headers, usage summaries, ANE
    /// power lines and the "poweravg" summary lines (they read <c>poweravg:</c>, not
    /// <c>power:</c>). A W suffix is accepted defensively next to the tool's mW.
    /// </summary>
    private static (double? CpuWatts, double? GpuWatts) ParseOutput(string stdout)
    {
        double? cpuWatts = null;
        double? gpuWatts = null;

        foreach (var rawLine in stdout.Split('\n'))
        {
            var line = rawLine.Trim();
            if (cpuWatts is null && TryParsePowerLine(line, "CPU", out var cpu))
            {
                cpuWatts = cpu;
            }
            else if (gpuWatts is null && TryParsePowerLine(line, "GPU", out var gpu))
            {
                gpuWatts = gpu;
            }

            if (cpuWatts is not null && gpuWatts is not null)
            {
                break; // both found — the rest of the output is irrelevant
            }
        }

        return (cpuWatts, gpuWatts);
    }

    /// <summary>
    /// One power line: <c>&lt;label&gt; power: &lt;value&gt; mW</c> (the tool's unit) or
    /// <c>&lt;label&gt; power: &lt;value&gt; W</c> (defensive). The number style admits a
    /// leading sign (so a negative reading reaches the value validation with its
    /// "power draw cannot be negative" message instead of being misreported as missing)
    /// but NOT "NaN"/"Infinity" text — those fail here and land in the missing-reading
    /// path. Returns false for everything else (unknown unit included — never guessed,
    /// #53); <paramref name="watts"/> is set to the value in watts (mW converted).
    /// </summary>
    private static bool TryParsePowerLine(string line, string label, out double? watts)
    {
        watts = null;

        const string Marker = " power:";
        if (!line.StartsWith(label, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var markerIndex = line.IndexOf(Marker, StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0)
        {
            return false; // e.g. a "poweravg:" line — not a power reading
        }

        var rest = line[(markerIndex + Marker.Length)..].Trim();
        var fields = rest.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (fields.Length < 2
            || !double.TryParse(fields[0], NumberStyles.Float | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
        {
            return false;
        }

        watts = fields[1].ToLowerInvariant() switch
        {
            "mw" => value / 1000.0, // mW → W — the tool's reported unit
            "w" => value,           // defensive: a W-suffixed reading passes through
            _ => null,              // unknown unit: skip, never guess (#53)
        };
        return watts is not null;
    }

    /// <summary>
    /// Value validation (the LhmCollector/#11 policy, macOS shape): negative or non-finite
    /// values are glitches — power draw cannot be negative (ticket #45) — logged once per
    /// label and skipped, never zero-filled (#53). A 0 W reading is legitimate (idle SoC)
    /// and passes. The parser's number style already rejects non-finite text, so the
    /// finite check here is pure defense for future format changes.
    /// </summary>
    private bool ValidatePower(double watts, string label)
    {
        if (double.IsFinite(watts) && watts >= 0.0)
        {
            return true;
        }

        _debugOnce.Log(
            $"powermetrics:invalid:{label.ToLowerInvariant()}",
            "powermetrics: skipping the {Label} power reading — value {Value} is negative or non-finite (power draw cannot be negative).",
            label,
            watts.ToString(CultureInfo.InvariantCulture));
        return false;
    }

    private static SensorSample BuildSensor(ComponentGroup component, string role, string name, double value) => new()
    {
        Key = SensorKeys.Build(component, 0, role), // one SoC: the instance index is always 0
        Component = component,
        Type = SensorType.Power, // power-only cut (ticket #45): the powermetrics sensors are power
        Value = value,
        Name = name,
    };
}
