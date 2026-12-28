using System.Globalization;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Microsoft.Extensions.Logging;

namespace Cpt.Collectors.Linux;

/// <summary>
/// CPU package power from the Linux powercap (RAPL) sysfs interface (ticket #3):
/// <c>/sys/class/powercap/intel-rapl*</c> and <c>amd_rapl*</c>.
/// <para>
/// <b>Discovery:</b> package-level domains only — <c>intel-rapl:N</c> / <c>amd_rapl:N</c>
/// (one package per socket). Sub-domains (<c>intel-rapl:N:M</c>: core, uncore, …) are
/// deliberately skipped: the ticket asks for CPU <i>package</i> power, and the sub-domain
/// counters would double-count the same silicon. Both known layouts are handled: the nested
/// one (<c>class/powercap/intel-rapl/intel-rapl:0/energy_uj</c>) and the flat one
/// (<c>class/powercap/intel-rapl:0/energy_uj</c>). Domains are enumerated in sorted order;
/// instance index <c>N</c> in <c>cpu-N.package_power</c> is the position in that sorted
/// list, so keys stay stable across cycles and reboots.
/// </para>
/// <para>
/// <b>Energy → power:</b> <c>energy_uj</c> is a cumulative microjoule counter, so power is
/// the delta over the sampling interval: <c>(Δenergy / 1e6) / Δt</c> with <paramref name="timeProvider"/>
/// (monotonic ticks, default <see cref="TimeProvider.System"/>). The <b>first cycle</b> has no
/// previous reading and therefore emits nothing — it only records the baselines (documented
/// choice: <see cref="SensorType"/> has no energy unit, and a cumulative counter is not a
/// meaningful sensor value). Counter wrap is handled via <c>max_energy_range_uj</c>
/// (wrapped delta = max − previous + current); a decrease that cannot be a wrap is treated as
/// a counter reset — that cycle is skipped and the current reading becomes the new baseline.
/// </para>
/// <para>
/// <b>Resilience:</b> every file read goes through <see cref="SysFsReader"/> (never throws);
/// missing/unreadable/garbage counters skip just that domain with a Debug log emitted at most
/// once per condition per process (no warning spam on machines/containers without RAPL, where
/// the collector simply returns zero sensors). The <c>collector.components.cpu</c> toggle is
/// respected (config is read once at startup — no hot reload).
/// </para>
/// <para>
/// <b>Thread safety:</b> <see cref="ReadAsync"/> assumes sequential callers — the host's single
/// sampling loop drives all collectors (review n5). Per-cycle state lives in locals; the
/// baseline dictionary is replaced wholesale each cycle and not locked (the fake collector
/// locks only because its seeded RNG state is shared across reads).
/// </para>
/// </summary>
public sealed class RaplCollector : ISensorCollector
{
    /// <summary>Stable collector name.</summary>
    public const string CollectorName = "rapl";

    private const string PowerCapPath = "class/powercap";
    private const string EnergyCounterFile = "energy_uj";
    private const string MaxRangeFile = "max_energy_range_uj";

    private readonly DebugOnceLogger _debugOnce;
    private readonly CollectorOptions _options;
    private readonly SysFsReader _sysfs;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Previous-cycle energy readings per domain (sysfs-relative path), the baseline for the
    /// next delta. Replaced wholesale each cycle, so domains that disappear do not leak.
    /// </summary>
    private Dictionary<string, (long EnergyUj, long Timestamp)> _previousReadings = new(StringComparer.Ordinal);

    /// <param name="logger">Collector diagnostics (debug-once policy; see class remarks).</param>
    /// <param name="options">Config snapshot; only the <c>cpu</c> component toggle is consulted.</param>
    /// <param name="sysfs">Sysfs access seam (tests point it at a fixture tree).</param>
    /// <param name="timeProvider">Monotonic clock for the delta interval (tests advance a fake).</param>
    public RaplCollector(ILogger<RaplCollector> logger, CollectorOptions options, SysFsReader sysfs, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sysfs);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _debugOnce = new DebugOnceLogger(logger);
        _options = options;
        _sysfs = sysfs;
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public string Name => CollectorName;

    /// <inheritdoc />
    public Task<IReadOnlyList<HardwareSensor>> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!ComponentToggles.IsEnabled(_options, ComponentGroup.Cpu))
        {
            return Task.FromResult<IReadOnlyList<HardwareSensor>>([]);
        }

        var domains = DiscoverPackageDomains();
        if (domains.Count == 0)
        {
            // Containers/VMs without RAPL land here: zero sensors, one Debug line, no spam.
            _debugOnce.Log(
                "rapl:no-domains",
                "RAPL: no powercap energy domains found under '{Path}' — skipping CPU package power.",
                PowerCapPath);
            return Task.FromResult<IReadOnlyList<HardwareSensor>>([]);
        }

        var hadPreviousReadings = _previousReadings.Count > 0;
        var sensors = new List<HardwareSensor>(domains.Count);
        var currentReadings = new Dictionary<string, (long EnergyUj, long Timestamp)>(StringComparer.Ordinal);
        var frequency = _timeProvider.TimestampFrequency;
        var now = _timeProvider.GetTimestamp();

        for (var index = 0; index < domains.Count; index++)
        {
            var domain = domains[index];
            var energyText = _sysfs.ReadFileText(Path.Combine(domain, EnergyCounterFile));
            if (energyText is null
                || !long.TryParse(energyText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var energyUj))
            {
                _debugOnce.Log(
                    $"rapl:unreadable:{domain}",
                    "RAPL: skipping domain '{Domain}' — energy counter missing or unreadable.",
                    domain);
                continue;
            }

            currentReadings[domain] = (energyUj, now);

            if (!_previousReadings.TryGetValue(domain, out var previous))
            {
                continue; // first cycle for this domain: baseline recorded, no delta yet
            }

            if (frequency <= 0)
            {
                _debugOnce.Log("rapl:bad-clock", "RAPL: the time provider reports a non-positive tick frequency — skipping power deltas.");
                continue;
            }

            var elapsedTicks = now - previous.Timestamp;
            if (elapsedTicks <= 0)
            {
                continue; // defensive: the clock did not advance
            }

            var deltaUj = energyUj - previous.EnergyUj;
            if (deltaUj < 0 && !TryResolveCounterWrap(domain, energyUj, previous.EnergyUj, out deltaUj))
            {
                continue; // wrap/reset unresolvable: skip this cycle, baseline already replaced
            }

            var powerWatts = deltaUj / 1_000_000.0 / ((double)elapsedTicks / frequency);
            sensors.Add(new HardwareSensor
            {
                Key = SensorKeys.Build(ComponentGroup.Cpu, index, "package_power"),
                Component = ComponentGroup.Cpu,
                Type = SensorType.Power,
                Value = powerWatts,
                Name = "CPU Package Power",
            });
        }

        _previousReadings = currentReadings;

        if (!hadPreviousReadings && currentReadings.Count > 0)
        {
            _debugOnce.Log(
                "rapl:first-cycle",
                "RAPL: recorded energy baselines for {Count} domain(s); power deltas are reported from the next cycle on.",
                currentReadings.Count);
        }

        return Task.FromResult<IReadOnlyList<HardwareSensor>>(sensors);
    }

    /// <summary>
    /// Collects the package-level RAPL domains under <c>class/powercap</c> in stable sorted
    /// order (both the nested <c>intel-rapl/</c> container layout and flat entries). Domains
    /// are identified by their sysfs leaf name, so a domain present in both layouts at once
    /// (pathological) is counted only once.
    /// </summary>
    private List<string> DiscoverPackageDomains()
    {
        var domains = new List<string>();
        var seenDomainNames = new HashSet<string>(StringComparer.Ordinal);
        var entries = _sysfs.ListDirectory(PowerCapPath);
        if (entries is null)
        {
            return domains; // missing/unreadable powercap class — reported via the no-domains log
        }

        foreach (var entry in entries)
        {
            if (!TryGetRapLLevels(entry, out var levels))
            {
                continue;
            }

            var entryPath = Path.Combine(PowerCapPath, entry);
            if (_sysfs.FileExists(Path.Combine(entryPath, EnergyCounterFile)))
            {
                // The entry carries a counter itself: package level (0/1) counts, sub-domains
                // (2+) are skipped — package power only (see class remarks).
                if (levels <= 1 && seenDomainNames.Add(entry))
                {
                    domains.Add(entryPath);
                }
            }
            else if (levels == 0)
            {
                // Container directory (e.g. intel-rapl/): inspect its children.
                foreach (var child in _sysfs.ListDirectory(entryPath) ?? [])
                {
                    if (TryGetRapLLevels(child, out var childLevels) && childLevels == 1
                        && seenDomainNames.Add(child)
                        && _sysfs.FileExists(Path.Combine(entryPath, child, EnergyCounterFile)))
                    {
                        domains.Add(Path.Combine(entryPath, child));
                    }
                }
            }
        }

        domains.Sort(StringComparer.Ordinal);
        return domains;
    }

    /// <summary>
    /// Parses a RAPL domain name into its nesting level: <c>intel-rapl</c>/<c>amd_rapl</c>
    /// (container) → 0, <c>…:N</c> (package) → 1, <c>…:N:M</c> (sub-domain) → 2+. Names with
    /// non-numeric segments after the vendor prefix are not RAPL domains at all.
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

    /// <summary>
    /// Resolves a decreasing energy counter: either it wrapped past <c>max_energy_range_uj</c>
    /// (then the delta is <c>max − previous + current</c>) or it is a reset (no valid delta —
    /// the caller skips the cycle and the current reading becomes the new baseline).
    /// </summary>
    private bool TryResolveCounterWrap(string domain, long currentUj, long previousUj, out long deltaUj)
    {
        deltaUj = -1;

        var maxRangeUj = TryReadPositiveLong(Path.Combine(domain, MaxRangeFile));
        if (maxRangeUj is null)
        {
            LogCounterReset(domain);
            return false;
        }

        if (currentUj >= maxRangeUj.Value)
        {
            _debugOnce.Log(
                $"rapl:out-of-range:{domain}",
                "RAPL: energy counter '{Domain}' reads {Current} µJ — at or above max_energy_range_uj ({Max}); treating the reading as invalid.",
                domain,
                currentUj,
                maxRangeUj.Value);
            return false;
        }

        var wrappedDelta = maxRangeUj.Value - previousUj + currentUj;
        if (wrappedDelta < 0)
        {
            // The previous baseline itself is stale beyond the range — treat as a reset.
            LogCounterReset(domain);
            return false;
        }

        deltaUj = wrappedDelta;
        return true;
    }

    private void LogCounterReset(string domain) =>
        _debugOnce.Log(
            $"rapl:reset:{domain}",
            "RAPL: energy counter '{Domain}' decreased without a usable wrap range — treating it as a counter reset; power resumes next cycle.",
            domain);

    private long? TryReadPositiveLong(string relativePath)
    {
        var text = _sysfs.ReadFileText(relativePath);
        if (text is not null
            && long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            && value > 0)
        {
            return value;
        }

        return null;
    }
}
