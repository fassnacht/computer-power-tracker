using Cpt.Core.Sensors;

namespace Cpt.Collectors;

/// <summary>
/// Reads hardware sensors from one source (platform API, fake hardware, …).
/// <para>
/// Implementations own both discovery and reading: <c>ReadAsync</c> returns the full,
/// currently known sensor set with fresh values. Keys must be built with
/// <see cref="SensorKeys.Build"/> so they stay stable across runs and reboots (see the
/// scheme documented there). Platform implementations (Linux RAPL/hwmon — ticket #3,
/// Windows LHM — ticket #11) come later; keep this interface simple so they can slot in.
/// </para>
/// <para>
/// <b>Key-space ownership:</b> collectors must own disjoint key spaces — two collectors
/// must never emit the same sensor key (e.g. RAPL and hwmon must not both claim
/// <c>cpu-0.package_power0</c>). The host warns on duplicate keys when merging collector
/// output; the sampling loop (ticket #14) must apply the same check before publishing.
/// </para>
/// </summary>
public interface ISensorCollector
{
    /// <summary>
    /// Stable, unique name of this collector (e.g. <c>fake</c>, <c>rapl</c>, <c>hwmon</c>,
    /// <c>lhm</c>). Used for logging/diagnostics only — never as part of sensor keys.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Discovers sensors (if not already discovered) and reads their current values.
    /// The returned list is a snapshot; callers must not mutate it.
    /// </summary>
    /// <param name="cancellationToken">Cancelation token; implementations should abort promptly.</param>
    /// <exception cref="OperationCanceledException">The token was canceled.</exception>
    Task<IReadOnlyList<HardwareSensor>> ReadAsync(CancellationToken cancellationToken = default);
}
