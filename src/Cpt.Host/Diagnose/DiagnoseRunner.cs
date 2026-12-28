using System.Runtime.InteropServices;
using Cpt.Collectors.Linux;
using Cpt.Collectors.Windows;

namespace Cpt.Host.Diagnose;

/// <summary>
/// Seam overrides for <see cref="DiagnoseRunner"/> (test seam): each member replaces the
/// production default for one probe's infrastructure (<c>null</c> = production default:
/// real <c>/sys</c>, real process runner, real PATH filesystem, real LHM monitor, real
/// battery API). Mirrors the collectors' injectable-seam pattern (SysFsReader root,
/// IProcessRunner, IHardwareMonitor) so every platform path is unit-testable on any OS.
/// </summary>
internal sealed record DiagnoseSeams
{
    /// <summary>Replaces the <c>/sys</c>-rooted <see cref="SysFsReader"/> (Linux probes).</summary>
    public SysFsReader? Sysfs { get; init; }

    /// <summary>Replaces the <see cref="ProcessRunner"/> (nvidia-smi queries).</summary>
    public IProcessRunner? ProcessRunner { get; init; }

    /// <summary>Replaces the <see cref="DiagnoseFilesystem"/> (nvidia-smi PATH lookup).</summary>
    public IDiagnoseFilesystem? Filesystem { get; init; }

    /// <summary>Replaces the <see cref="LhmHardwareMonitor"/> (Windows LHM probe).</summary>
    public IHardwareMonitor? HardwareMonitor { get; init; }

    /// <summary>Replaces the <see cref="WindowsBatteryStatusProbe"/> (Windows battery section).</summary>
    public IBatteryStatusProbe? BatteryProbe { get; init; }
}

/// <summary>
/// Assembles the one-shot diagnose report (ticket #46): picks the platform's probes
/// (<see cref="OperatingSystem"/> in production; explicit flags in tests), runs each behind
/// a degradation guard (a probe throwing must never take down the report — the section
/// degrades to a failure verdict), aggregates the would-publish dry-run keys (power only,
/// sorted, deduplicated) and exposes the script-friendly readability signal
/// (<see cref="DiagnoseReport.HasReadablePowerSource"/> — the exit-code basis).
/// <para>
/// The runner is config-free by design: no YAML, no MQTT, no sampling — the diagnosis
/// answers "what CAN this machine monitor?" independently of how the product is configured
/// (and works on a machine whose config is missing or broken — exactly the audience of
/// ticket #46).
/// </para>
/// </summary>
public sealed class DiagnoseRunner
{
    private readonly bool _linux;
    private readonly bool _windows;
    private readonly DiagnoseSeams? _seams;
    private readonly IReadOnlyList<IDiagnoseProbe>? _extraProbes;

    /// <summary>Production runner: real platform detection, real probe infrastructure.</summary>
    public DiagnoseRunner()
        : this(
            linux: OperatingSystem.IsLinux(),
            windows: OperatingSystem.IsWindows(),
            seams: null,
            extraProbes: null)
    {
    }

    /// <summary>
    /// Test seam: explicit platform flags instead of <see cref="OperatingSystem"/> checks,
    /// optional seam overrides and optional extra probes (the collectors' registration-seam
    /// pattern — every platform path runs on any OS).
    /// </summary>
    internal DiagnoseRunner(
        bool linux,
        bool windows,
        DiagnoseSeams? seams,
        IReadOnlyList<IDiagnoseProbe>? extraProbes)
    {
        _linux = linux;
        _windows = windows;
        _seams = seams;
        _extraProbes = extraProbes;
    }

    /// <summary>
    /// Runs the platform's probes and assembles the report. Individual probe failures degrade
    /// to a failure verdict inside their section; cancellation propagates (shutdown is not a
    /// probe failure — the pipeline-wide rule).
    /// </summary>
    public async Task<DiagnoseReport> RunAsync(CancellationToken cancellationToken = default)
    {
        var sections = new List<DiagnoseSection>();

        if (_linux)
        {
            var sysfs = _seams?.Sysfs ?? new SysFsReader();
            sections.Add(await RunProbeAsync(new LinuxRaplProbe(sysfs), cancellationToken).ConfigureAwait(false));
            sections.Add(await RunProbeAsync(new LinuxHwmonProbe(sysfs), cancellationToken).ConfigureAwait(false));
            sections.Add(await RunProbeAsync(
                new LinuxGpuProbe(
                    sysfs,
                    _seams?.ProcessRunner ?? new ProcessRunner(),
                    _seams?.Filesystem ?? new DiagnoseFilesystem()),
                cancellationToken).ConfigureAwait(false));
            sections.Add(await RunProbeAsync(new LinuxPowerSupplyProbe(sysfs), cancellationToken).ConfigureAwait(false));
        }
        else if (_windows)
        {
            sections.Add(await RunProbeAsync(
                new WindowsLhmProbe(_seams?.HardwareMonitor ?? new LhmHardwareMonitor()),
                cancellationToken).ConfigureAwait(false));
            sections.Add(await RunProbeAsync(
                new WindowsBatteryProbe(_seams?.BatteryProbe ?? new WindowsBatteryStatusProbe()),
                cancellationToken).ConfigureAwait(false));
        }
        else
        {
            sections.Add(new DiagnoseSection(
                "Platform support",
                $"No power-source probes for {PlatformLabel} yet — macOS support is planned (roadmap Phase 7). " +
                "Nothing can be diagnosed on this platform.",
                []));
        }

        if (_extraProbes is not null)
        {
            foreach (var probe in _extraProbes)
            {
                sections.Add(await RunProbeAsync(probe, cancellationToken).ConfigureAwait(false));
            }
        }

        // Would-publish dry run: every key the collectors would produce from the readable
        // sources (power only). Sorted ordinally for a stable output order; distinct() is a
        // defensive dedup — the platform probes own disjoint key spaces by construction.
        var keys = sections
            .SelectMany(section => section.Sources)
            .Where(source => source.Status == DiagnoseSourceStatus.Readable)
            .SelectMany(source => source.Keys)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();

        return new DiagnoseReport(PlatformLabel, sections, keys);
    }

    /// <summary>The human-readable platform identity of the report.</summary>
    private string PlatformLabel =>
        _linux ? "Linux"
        : _windows ? "Windows"
        : RuntimeInformation.OSDescription;

    /// <summary>
    /// Runs one probe behind the degradation guard: probes are defensive by contract, but an
    /// unexpected failure (a seam that throws against its contract, a future regression) must
    /// not crash the one-shot diagnosis — the section degrades to a failure verdict and the
    /// remaining probes still run. Cancellation propagates (shutdown is not a probe failure).
    /// </summary>
    private static async Task<DiagnoseSection> RunProbeAsync(IDiagnoseProbe probe, CancellationToken cancellationToken)
    {
        try
        {
            return await probe.ProbeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new DiagnoseSection(
                probe.SectionTitle,
                $"The probe failed unexpectedly: {ex.Message}. The remaining probes still ran.",
                []);
        }
    }
}
