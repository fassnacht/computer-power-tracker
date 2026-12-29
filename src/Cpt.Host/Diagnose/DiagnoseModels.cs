namespace Cpt.Host.Diagnose;

/// <summary>
/// The capability verdict of one power source in a <see cref="DiagnoseReport"/> (ticket #46).
/// </summary>
public enum DiagnoseSourceStatus
{
    /// <summary>
    /// The source exists and its power readings can be read — it contributes
    /// <see cref="DiagnoseSource.Keys"/> to the would-publish dry run.
    /// </summary>
    Readable,

    /// <summary>
    /// The source exists but its readings cannot be read (permissions, driver support,
    /// garbage values) — <see cref="DiagnoseSource.Detail"/> explains why.
    /// </summary>
    PresentNotReadable,

    /// <summary>
    /// The source exists but the product deliberately does not collect from it
    /// (e.g. GPU power via the nouveau driver — a known gap, ticket #32; a radeon card
    /// is instead <see cref="PresentNotReadable"/> — its hwmon chip carries no power
    /// channel; or a battery/power-supply device — informational only).
    /// </summary>
    PresentNotCollected,

    /// <summary>
    /// The mechanism that would provide the source failed to initialize (e.g. the
    /// LibreHardwareMonitor API refuses to open, the nvidia-smi query fails) —
    /// <see cref="DiagnoseSource.Detail"/> carries the reported reason.
    /// </summary>
    Unavailable,

    /// <summary>The source is not found on this machine at all.</summary>
    Absent,
}

/// <summary>
/// One power source as inspected by a probe: what it is, whether it exists, whether it is
/// readable, why not, and which sensor keys it would contribute to the would-publish dry
/// run (ticket #46). <see cref="Keys"/> is only non-empty for <see cref="DiagnoseSourceStatus.Readable"/>
/// sources — the keys are exactly what the corresponding collector would publish for this
/// source (power sensors only).
/// </summary>
/// <param name="Name">Human-readable identity (e.g. <c>intel-rapl:0</c>, <c>hwmon1 (nct6775)</c>, <c>card0 (amdgpu)</c>).</param>
/// <param name="Status">The capability verdict.</param>
/// <param name="Detail">Short explanation: why not readable/collected, or what makes it readable. Optional.</param>
/// <param name="Keys">The power sensor keys this source would publish (sorted by the aggregating runner).</param>
public sealed record DiagnoseSource(
    string Name,
    DiagnoseSourceStatus Status,
    string? Detail,
    IReadOnlyList<string> Keys);

/// <summary>
/// One platform section of the diagnose report (ticket #46): a title, a one-line verdict
/// (the section-level summary — including the "why" when the whole source class is absent)
/// and the individual sources found.
/// </summary>
/// <param name="Title">Section heading (e.g. "CPU package power (RAPL / powercap)").</param>
/// <param name="Verdict">One-line section summary; required — it carries the absence reason when no source was found.</param>
/// <param name="Sources">The individual sources; empty when the whole class is absent (the verdict then explains).</param>
public sealed record DiagnoseSection(string Title, string Verdict, IReadOnlyList<DiagnoseSource> Sources);

/// <summary>
/// The assembled one-shot diagnose report (ticket #46): per-platform sections, the aggregated
/// would-publish dry-run keys (power sensors only) and the platform identity.
/// </summary>
/// <param name="Platform">Human-readable platform identity (e.g. "Linux", "Windows", or the OS description on unsupported platforms).</param>
/// <param name="Sections">The platform's source sections, in probe order.</param>
/// <param name="WouldPublishKeys">
/// Every sensor key the collectors would publish from the readable sources (power only),
/// sorted ordinally and deduplicated. Empty when no power source is readable.
/// </param>
public sealed record DiagnoseReport(string Platform, IReadOnlyList<DiagnoseSection> Sections, IReadOnlyList<string> WouldPublishKeys)
{
    /// <summary>
    /// Whether at least one readable power source was found — the script-friendly signal
    /// behind the exit code (0 = readable power source found, 1 = none; the report itself is
    /// always written to stdout).
    /// </summary>
    public bool HasReadablePowerSource => WouldPublishKeys.Count > 0;
}

/// <summary>The outcome of the Windows battery presence probe (ticket #46 — informational only).</summary>
public enum BatteryProbeOutcome
{
    /// <summary>A system battery is present.</summary>
    Present,

    /// <summary>The machine has no battery (desktop/server).</summary>
    Absent,

    /// <summary>The power-status API could not determine the outcome.</summary>
    Unknown,

    /// <summary>The probe could not run (e.g. off-Windows, API call failure).</summary>
    Unavailable,
}

/// <summary>
/// The result of a <see cref="IBatteryStatusProbe"/>: the outcome plus a short human-readable
/// detail (charge state, percentage, power source) — optional, never an exception carrier.
/// </summary>
/// <param name="Outcome">The outcome.</param>
/// <param name="Detail">Short explanation (e.g. "charging, 87%, on AC power"); may be null.</param>
public sealed record BatteryStatus(BatteryProbeOutcome Outcome, string? Detail);

/// <summary>
/// Seam for the Windows battery presence check (ticket #46): a thin, never-throwing
/// abstraction over <c>kernel32</c>'s <c>GetSystemPowerStatus</c>, so the report assembly is
/// unit-testable on any OS — the same philosophy as <c>IProcessRunner</c> (ticket #3) and
/// <c>IHardwareMonitor</c> (ticket #11). The production implementation
/// (<see cref="WindowsBatteryStatusProbe"/>) only invokes the API behind an
/// <see cref="OperatingSystem.IsWindows"/> gate.
/// <para>
/// Scope note: the probe answers "is a battery present?" as INFORMATION — the product does
/// not collect battery sensors. The WMI-based fallback for when the LHM driver cannot load
/// (ticket #36) provides basic system info — CPU model and OS name — not battery data.
/// </para>
/// </summary>
public interface IBatteryStatusProbe
{
    /// <summary>Probes the battery state. Never throws — failures degrade to <see cref="BatteryProbeOutcome.Unavailable"/>.</summary>
    BatteryStatus Probe();
}

/// <summary>
/// Filesystem existence seam for paths outside the sysfs tree (ticket #46): the GPU probe
/// uses it to answer "is nvidia-smi on PATH?" without spawning anything. Mirrors the
/// defensive contract of <c>SysFsReader.FileExists</c>: never throws, degrades to <c>false</c>.
/// </summary>
public interface IDiagnoseFilesystem
{
    /// <summary>Whether a file exists at the absolute path. Never throws.</summary>
    bool FileExists(string path);
}

/// <summary>Default <see cref="IDiagnoseFilesystem"/>: <see cref="File.Exists"/> with exceptions degraded to <c>false</c>.</summary>
public sealed class DiagnoseFilesystem : IDiagnoseFilesystem
{
    /// <inheritdoc />
    public bool FileExists(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        try
        {
            return File.Exists(path);
        }
        catch (Exception)
        {
            // Defensive contract (mirrors SysFsReader.FileExists): existence checks never throw.
            return false;
        }
    }
}

/// <summary>
/// One probe contributing a section to the diagnose report (ticket #46). Probes are
/// self-contained (their own area under <c>Cpt.Host/Diagnose</c>) and reuse only public
/// collector seams (<c>SysFsReader</c>, <c>IProcessRunner</c>, <c>IHardwareMonitor</c>) —
/// they never touch collector internals (ownership boundary with the parallel streams).
/// <para>
/// Probes are defensive by contract (degrade to verdicts/reasons, never throw; cancellation
/// propagates like everywhere else in the pipeline); the runner additionally guards every
/// probe call so an unexpected failure still yields a report.
/// </para>
/// </summary>
public interface IDiagnoseProbe
{
    /// <summary>The section title (also used for the runner's degraded fallback section).</summary>
    string SectionTitle { get; }

    /// <summary>Runs the probe and returns its section. Never throws (see interface remarks).</summary>
    Task<DiagnoseSection> ProbeAsync(CancellationToken cancellationToken = default);
}
