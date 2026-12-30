using Cpt.Collectors.macOS;
using Cpt.Core.Sensors;

namespace Cpt.Host.Diagnose;

/// <summary>
/// macOS SoC power probe for the diagnose report (ticket #111 — the macOS mirror of the
/// Windows LHM probe and the Linux RAPL probe): reports whether <c>powermetrics</c> — the
/// macOS CPU/GPU power source — is reachable from this process. The gate is ROOT STATUS,
/// probed through the collector's own <see cref="IRootAccessProbe"/> seam (the same seam
/// <see cref="PowerMetricsCollector"/> consumes; production is the OS-gated
/// <see cref="RootAccessProbe"/>): powermetrics must be invoked as the superuser
/// (spike-verified on the #12 target hardware — a non-root run exits 1 with "powermetrics
/// must be invoked as the superuser" and empty stdout), so root means the cpu/gpu SoC
/// power source is reachable and non-root means the one-time-warning remedy path
/// (elevated run; the root LaunchDaemon service mode is planned, #113).
/// <para>
/// <b>Why the root check and not a tool run:</b> the ticket defines availability as the
/// root check — the process token is fixed for the process lifetime (#79 rationale: probe
/// once, never re-probe), and the tool itself ships with macOS. A root run would also cost
/// a ~1 s sample window; the one-shot diagnosis stays lightweight. The report states what
/// the ELEVATED collector would publish — the dry-run keys are the collector's
/// (one Apple Silicon SoC → instance index always 0; the keys mirror
/// <see cref="PowerMetricsCollector"/>'s sanitized labels exactly, built through the same
/// <see cref="SensorKeys.Build"/> scheme).
/// </para>
/// <para>
/// The values powermetrics reports are energy-model estimates, not metrology (its man
/// page documents them as estimates) — the detail line says so, the way the README does.
/// The whole-system power sensor (<c>system-0.system_power</c>, #118) is NOT root-gated —
/// the non-root remedy text says so explicitly, so the report never suggests elevation is
/// needed for what is already collected unprivileged.
/// </para>
/// </summary>
public sealed class MacOSPowerMetricsProbe : IDiagnoseProbe
{
    private readonly IRootAccessProbe _rootAccess;

    /// <param name="rootAccess">Root-status seam (tests inject a fake; production is <see cref="RootAccessProbe"/>).</param>
    public MacOSPowerMetricsProbe(IRootAccessProbe rootAccess)
    {
        ArgumentNullException.ThrowIfNull(rootAccess);
        _rootAccess = rootAccess;
    }

    /// <inheritdoc />
    public string SectionTitle => "macOS SoC power (powermetrics)";

    /// <inheritdoc />
    public Task<DiagnoseSection> ProbeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var isRoot = _rootAccess.IsRoot(); // probe-once policy: the token is fixed (#79)

        DiagnoseSource source = isRoot
            ? new DiagnoseSource(
                "powermetrics",
                DiagnoseSourceStatus.Readable,
                "the process runs as root — powermetrics can be invoked (it is root-gated: a non-root run exits " +
                "\"must be invoked as the superuser\"). The values are the tool's SoC energy-model estimates, not " +
                "metrology; an elevated run collects them per sampling cycle.",
                [
                    SensorKeys.Build(ComponentGroup.Cpu, 0, "cpu_power"),  // one SoC: index always 0 — the collector's rule
                    SensorKeys.Build(ComponentGroup.Gpu, 0, "gpu_power"),
                ])
            : new DiagnoseSource(
                "powermetrics",
                DiagnoseSourceStatus.PresentNotReadable,
                "powermetrics is root-gated — this process is not root, so a run would exit \"must be invoked as " +
                "the superuser\" and cpu/gpu power would not be collected. Remedy: run computer-power-tracker " +
                "elevated (e.g. with sudo); the root-run LaunchDaemon service mode (planned, #113) is unaffected. " +
                "The whole-system power sensor (system-0.system_power) is NOT affected — it reads unprivileged " +
                "ioreg sources (#118).",
                []);

        var verdict = isRoot
            ? "The process runs as root — powermetrics (the macOS SoC power source) is reachable; cpu/gpu power " +
              "would be collected (energy-model estimates)."
            : "The process is not root — powermetrics requires elevation (\"must be invoked as the superuser\"), " +
              "so cpu/gpu power is not collected; the whole-system power sensor (#118) is unaffected.";

        return Task.FromResult(new DiagnoseSection(SectionTitle, verdict, [source]));
    }
}
