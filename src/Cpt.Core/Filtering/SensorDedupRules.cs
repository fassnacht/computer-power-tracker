using Cpt.Core.Sensors;

namespace Cpt.Core.Filtering;

/// <summary>
/// The DEFAULT dedup rules of the filter pipeline (ticket #6): rules that suppress
/// sensors measuring the same physical quantity through more than one source, so the
/// published set (and the Phase 5 power estimation, which consumes the deduped set)
/// never double-counts. The rules live here — in code, as a documented table — not in
/// the config schema; an explicit <c>enabled: true</c> override EXEMPTS a sensor from
/// suppression (explicit user intent beats a default rule), and include/exclude
/// patterns shape the set before the rules run.
/// <para>
/// <b>Rule table (domain analysis of the actual collectors — keys per
/// <see cref="SensorKeys"/>):</b>
/// <list type="number">
/// <item><description>
/// <b>D1 — CPU power: RAPL/package power preferred over motherboard power channels.</b>
/// Sources: the RAPL collector emits <c>cpu-N.package_power</c> (Linux powercap, the
/// kernel-derived package power — the ticket's example); LHM emits the CPU package
/// power in the <c>cpu</c> group on Windows; the fake collector emits
/// <c>cpu-0.package_power0</c>/<c>cpu-0.core_power0</c>. Consumer boards additionally
/// expose CPU/VRM power through Super I/O hwmon channels
/// (<c>motherboard-N.powerX</c>, including the collector's computed V×I fallbacks)
/// that measure the SAME silicon — summing both double-counts. Rule: when at least one
/// <see cref="ComponentGroup.Cpu"/> power sensor is present, motherboard power sensors
/// whose display name marks them as CPU power are suppressed. The name markers
/// (<c>cpu</c>, <c>core</c>, <c>package</c> — case-insensitive) are the only available
/// signal: hwmon power CHANNELS (<c>power1</c>, …) carry no semantic key, and the
/// channel labels ("CPU Power", "CPU Core Power", "Vcore"…) are the conventional
/// indicator. Heuristic by nature — a board labeling a genuinely separate rail with a
/// CPU-ish name would be suppressed too; the <c>enabled: true</c> override is the
/// escape hatch.
/// </description></item>
/// </list>
/// <b>Domains examined and deliberately NOT ruled (no default suppression):</b>
/// <list type="bullet">
/// <item><description><b>CPU package vs CPU core power</b> (both <c>cpu</c> group):
/// different physical quantities (package = whole socket incl. IMC/uncore; core = the
/// cores), reported side by side by design (LHM/RAPL/fake) — not duplicates.</description></item>
/// <item><description><b>GPU power</b>: the gpu collector owns the GPU key space; the
/// hwmon collector skips GPU-owned chips (amdgpu/nvidia/nouveau/radeon — the ticket #3
/// split), so no second source exists on Linux; LHM (Windows) reports GPU power once.</description></item>
/// <item><description><b>Storage power/temperature</b>: nvme chips map exclusively to
/// the <c>storage</c> group, and the hwmon collector already prefers a direct
/// <c>powerN_input</c> over a computed V×I for the same channel internally — no
/// cross-source duplicate reaches the filter.</description></item>
/// <item><description><b>Temperatures</b>: the chip→group mapping (coretemp/k10temp →
/// <c>cpu</c>, nvme → <c>storage</c>, Super I/O/ACPI → <c>motherboard</c>) plus the
/// platform split (Linux hwmon vs Windows LHM) keep sources disjoint; distinct chips
/// measure distinct physical locations — duplicates would be false positives.</description></item>
/// <item><description><b>Fans and voltages</b>: the cross-component <c>fans</c>/<c>voltages</c>
/// groups aggregate DIFFERENT physical fans/rails from different chips (the same fan
/// never appears under two chips) — no duplicates.</description></item>
/// </list>
/// New domains join this table as new collectors land (Phase 7/macOS): a rule is added
/// only when two sources demonstrably measure the same quantity.
/// </para>
/// </summary>
internal static class SensorDedupRules
{
    /// <summary>
    /// Display-name markers (case-insensitive) identifying a motherboard power channel
    /// as CPU power under rule D1 (see the class remarks). Substring match — "Vcore"
    /// is covered by "core"; the markers are deliberately coarse (a heuristic signal,
    /// not a taxonomy).
    /// </summary>
    private static readonly string[] CpuPowerNameMarkers = ["cpu", "core", "package"];

    /// <summary>
    /// Applies the default rules to the stage-3 survivor set and returns the output set
    /// (input order preserved). Pure: the inputs are not mutated, suppressions are
    /// reported as <see cref="FilterDiagnosticLevel.Debug"/> diagnostics (expected
    /// behavior, not a problem — the host logs them at Debug, once per run).
    /// </summary>
    /// <param name="sensors">The sensors surviving toggles/patterns/overrides (raw keys
    /// intact — the rules key off component/type/name, never off resolved topic keys).</param>
    /// <param name="explicitlyEnabledKeys">Keys carrying an explicit
    /// <c>enabled: true</c> override — exempt from suppression (user intent wins).</param>
    /// <param name="diagnostics">The pipeline diagnostic list (appended to).</param>
    public static IReadOnlyList<HardwareSensor> Apply(
        IReadOnlyList<HardwareSensor> sensors,
        IReadOnlySet<string> explicitlyEnabledKeys,
        List<FilterDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(sensors);
        ArgumentNullException.ThrowIfNull(explicitlyEnabledKeys);
        ArgumentNullException.ThrowIfNull(diagnostics);

        // Rule D1 — CPU power: the preferred source set (RAPL/LHM/fake package power).
        HardwareSensor? preferredCpuPower = null;
        foreach (var sensor in sensors)
        {
            if (sensor.Component == ComponentGroup.Cpu && sensor.Type == SensorType.Power)
            {
                preferredCpuPower = sensor;
                break;
            }
        }

        if (preferredCpuPower is null)
        {
            return sensors; // no CPU power source → nothing for D1 to suppress
        }

        var suppressed = new List<HardwareSensor>();
        foreach (var sensor in sensors)
        {
            if (IsCpuPowerMotherboardChannel(sensor) && !explicitlyEnabledKeys.Contains(sensor.Key))
            {
                suppressed.Add(sensor);
                diagnostics.Add(new FilterDiagnostic(
                    FilterDiagnosticLevel.Debug,
                    "filter:dedup-suppressed:" + sensor.Key,
                    $"Suppressed '{sensor.Key}' — default dedup rule D1: '{preferredCpuPower.Key}' " +
                    "(CPU package power) already covers it; a motherboard power channel measuring CPU " +
                    "power would double-count. Add an 'enabled: true' override for this sensor if it " +
                    "is a genuinely separate rail."));
            }
        }

        if (suppressed.Count == 0)
        {
            return sensors;
        }

        var suppressedKeys = suppressed.Select(sensor => sensor.Key).ToHashSet(StringComparer.Ordinal);
        return sensors.Where(sensor => !suppressedKeys.Contains(sensor.Key)).ToList();
    }

    /// <summary>
    /// Rule D1 candidate test: a motherboard power channel whose display name marks it
    /// as CPU power (see <see cref="CpuPowerNameMarkers"/>). Only
    /// <see cref="ComponentGroup.Motherboard"/> <see cref="SensorType.Power"/> sensors
    /// qualify — a fan or voltage named "CPU …" is a different quantity and never a
    /// CPU-power duplicate.
    /// </summary>
    private static bool IsCpuPowerMotherboardChannel(HardwareSensor sensor)
    {
        if (sensor.Component != ComponentGroup.Motherboard || sensor.Type != SensorType.Power)
        {
            return false;
        }

        foreach (var marker in CpuPowerNameMarkers)
        {
            if (sensor.Name.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
