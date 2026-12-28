using System.Globalization;
using Cpt.Collectors.Linux;

namespace Cpt.Host.Diagnose;

/// <summary>
/// RAPL (powercap) CPU package power probe for the diagnose report (ticket #46): enumerates
/// the powercap zones under <c>/sys/class/powercap</c> and reports, per zone, whether it
/// exists, whether its energy counter is readable, and — for readable package-level domains —
/// the sensor key the RAPL collector would publish (<c>cpu-N.package_power</c>).
/// <para>
/// <b>Discovery mirrors <c>RaplCollector</c> exactly</b> (same layouts, same naming rules,
/// same sorted order — duplicated standalone in this area per the ownership boundary, so the
/// dry-run keys cannot drift from collector registration): the nested container layout
/// (<c>intel-rapl/intel-rapl:0/energy_uj</c>) and the flat layout (<c>intel-rapl:0/energy_uj</c>),
/// vendor prefixes <c>intel-rapl</c>/<c>amd_rapl</c>, package level (level 1) collected,
/// sub-domains (level 2+) deliberately not (package power only — sub-domain counters would
/// double-count the same silicon). The instance index <c>N</c> is the position in the sorted
/// list of package domains whose <c>energy_uj</c> file exists — including domains whose
/// counter turns out unreadable (the collector keeps their index slot: keys stay stable).
/// </para>
/// <para>
/// <b>Readability:</b> a domain is readable when its <c>energy_uj</c> file exists AND reads
/// as an integer (the collector derives power from the counter's delta over the sampling
/// interval — the first cycle only records baselines, which is a runtime detail, not a
/// capability gap). Missing counter → not collectible; existing-but-unreadable (permissions,
/// I/O) or garbage content → <see cref="DiagnoseSourceStatus.PresentNotReadable"/> with the
/// reason. All reads go through <see cref="SysFsReader"/> (never throws).
/// </para>
/// </summary>
public sealed class LinuxRaplProbe : IDiagnoseProbe
{
    private const string PowerCapPath = "class/powercap";
    private const string EnergyCounterFile = "energy_uj";

    private readonly SysFsReader _sysfs;

    /// <param name="sysfs">Sysfs access seam (tests point it at a fixture tree).</param>
    public LinuxRaplProbe(SysFsReader sysfs)
    {
        ArgumentNullException.ThrowIfNull(sysfs);
        _sysfs = sysfs;
    }

    /// <inheritdoc />
    public string SectionTitle => "CPU package power (RAPL / powercap)";

    /// <inheritdoc />
    public Task<DiagnoseSection> ProbeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var entries = _sysfs.ListDirectory(PowerCapPath);
        if (entries is null)
        {
            return Task.FromResult<DiagnoseSection>(new DiagnoseSection(
                SectionTitle,
                $"/sys/{PowerCapPath} not found — CPU power via RAPL is unavailable in this environment " +
                "(common in VMs/containers; the powercap/intel_rapl driver may also not be loaded).",
                []));
        }

        // Mirror RaplCollector.DiscoverPackageDomains: collect package domains (energy file
        // exists) AND remember every other RAPL entry for the per-zone source lines.
        var domains = new List<(string Path, string Name)>();
        var subDomains = new List<string>();
        var otherEntries = new List<string>();
        var seenDomainNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in entries) // ordinal-sorted → stable order
        {
            if (!TryGetRapLLevels(entry, out var levels))
            {
                continue; // not a RAPL domain name
            }

            var entryPath = Path.Combine(PowerCapPath, entry);
            if (_sysfs.FileExists(Path.Combine(entryPath, EnergyCounterFile)))
            {
                // The entry carries a counter itself: package level (<= 1, mirroring the
                // collector's levels <= 1 rule) counts, sub-domains (2+) are reported as
                // deliberately-not-collected.
                if (levels <= 1)
                {
                    if (seenDomainNames.Add(entry))
                    {
                        domains.Add((entryPath, entry));
                    }
                }
                else if (seenDomainNames.Add(entry))
                {
                    subDomains.Add(entry);
                }
            }
            else if (levels == 0)
            {
                // Container directory (e.g. intel-rapl/): inspect its children.
                foreach (var child in _sysfs.ListDirectory(entryPath) ?? [])
                {
                    if (!TryGetRapLLevels(child, out var childLevels) || !seenDomainNames.Add(child))
                    {
                        continue;
                    }

                    var childPath = Path.Combine(entryPath, child);
                    if (childLevels == 1 && _sysfs.FileExists(Path.Combine(childPath, EnergyCounterFile)))
                    {
                        domains.Add((childPath, child));
                    }
                    else if (childLevels >= 2)
                    {
                        subDomains.Add(child);
                    }
                }
            }
            else
            {
                // A RAPL-named entry without an energy counter at package level: not
                // collectible — reported as such (the collector would skip it silently).
                otherEntries.Add(entry);
            }
        }

        domains.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path)); // collector: sorted domain paths

        var sources = new List<DiagnoseSource>(domains.Count + subDomains.Count + otherEntries.Count);

        for (var index = 0; index < domains.Count; index++)
        {
            var (domainPath, domainName) = domains[index];
            var energyText = _sysfs.ReadFileText(Path.Combine(domainPath, EnergyCounterFile));
            if (energyText is null)
            {
                sources.Add(new DiagnoseSource(
                    domainName,
                    DiagnoseSourceStatus.PresentNotReadable,
                    $"energy counter '{EnergyCounterFile}' exists but is unreadable — permissions (root-only?) or an I/O error.",
                    []));
            }
            else if (!long.TryParse(energyText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                sources.Add(new DiagnoseSource(
                    domainName,
                    DiagnoseSourceStatus.PresentNotReadable,
                    $"energy counter '{EnergyCounterFile}' is not a number — the zone is present but not collectible.",
                    []));
            }
            else
            {
                // Key scheme mirrors RaplCollector: cpu-{sorted index}.package_power.
                sources.Add(new DiagnoseSource(
                    domainName,
                    DiagnoseSourceStatus.Readable,
                    $"energy counter readable — power is the counter's delta over the sampling interval (the first cycle only records baselines).",
                    [$"cpu-{index.ToString(CultureInfo.InvariantCulture)}.package_power"]));
            }
        }

        foreach (var domainName in subDomains)
        {
            sources.Add(new DiagnoseSource(
                domainName,
                DiagnoseSourceStatus.PresentNotCollected,
                "sub-domain — the collector reports CPU package power only (sub-domain counters would double-count the same silicon, by design).",
                []));
        }

        foreach (var entryName in otherEntries)
        {
            sources.Add(new DiagnoseSource(
                entryName,
                DiagnoseSourceStatus.PresentNotReadable,
                $"no '{EnergyCounterFile}' counter file exposed — nothing to read (no read attempted; not a permissions issue — real powercap zones always expose the counter).",
                []));
        }

        var readableCount = sources.Count(source => source.Status == DiagnoseSourceStatus.Readable);
        var verdict = $"{PowerCapPath}: {domains.Count + subDomains.Count + otherEntries.Count} RAPL zone(s) — " +
            $"{domains.Count} package domain(s), {subDomains.Count} sub-domain(s); {readableCount} package domain(s) readable.";
        return Task.FromResult(new DiagnoseSection(SectionTitle, verdict, sources));
    }

    /// <summary>
    /// Parses a RAPL domain name into its nesting level — identical rules to
    /// <c>RaplCollector.TryGetRapLLevels</c> (standalone copy per the ownership boundary):
    /// <c>intel-rapl</c>/<c>amd_rapl</c> (container) → 0, <c>…:N</c> (package) → 1,
    /// <c>…:N:M</c> (sub-domain) → 2+.
    /// </summary>
    private static bool TryGetRapLLevels(string name, out int levels)
    {
        levels = -1;

        var parts = name.Split(':');
        if (parts[0] is not ("intel-rapl" or "amd_rapl"))
        {
            return false;
        }

        if (parts.Length == 1)
        {
            levels = 0;
            return true;
        }

        foreach (var part in parts[1..])
        {
            if (part.Length == 0 || !part.All(char.IsAsciiDigit))
            {
                return false;
            }
        }

        levels = parts.Length - 1;
        return true;
    }
}
