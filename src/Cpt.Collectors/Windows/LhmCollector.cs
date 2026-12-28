using System.Globalization;
using Cpt.Collectors.Linux;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Microsoft.Extensions.Logging;

namespace Cpt.Collectors.Windows;

/// <summary>
/// Windows hardware sensors via LibreHardwareMonitorLib (ticket #11), read through the
/// <see cref="IHardwareMonitor"/> seam: CPU temperatures and power (MSR/ECE where the
/// driver allows), GPU (NVIDIA/AMD/Intel) temperatures/power/fans/voltages, motherboard
/// temperatures/fans/voltages (the Super I/O chips LHM reports as motherboard
/// sub-hardware), DIMM temperatures and NVMe/SATA temperatures where SMART is
/// accessible.
/// <para>
/// <b>Hardware → component group mapping</b> (mirrors the hwmon collector's rules):
/// <list type="table">
/// <listheader><term>LHM hardware kind / sensor</term><description>component group</description></listheader>
/// <item><term>CPU temperature/power</term><description><c>cpu</c></description></item>
/// <item><term>GPU temperature/power</term><description><c>gpu</c></description></item>
/// <item><term>mainboard/Super I/O temperature/power</term><description><c>motherboard</c></description></item>
/// <item><term>DIMM temperature</term><description><c>memory</c></description></item>
/// <item><term>storage temperature</term><description><c>storage</c></description></item>
/// <item><term>any fan sensor</term><description><c>fans</c> (cross-component, like hwmon)</description></item>
/// <item><term>any voltage sensor</term><description><c>voltages</c> (cross-component, like hwmon)</description></item>
/// </list>
/// LHM sensor types without a counterpart in <see cref="SensorType"/> (clock, load,
/// control, …) are not collected.
/// </para>
/// <para>
/// <b>Keys:</b> instance indices run per component group over the hardware nodes that
/// structurally contribute to it, sorted by their stable LHM identifier
/// (<c>/intelcpu/0</c>, <c>/gpu-nvidia/1</c>, <c>/lpc/nct6779d/0</c>, …) — the Windows
/// analogue of the Linux collectors' sorted-device-path order. Roles are the sanitized
/// LHM sensor names (e.g. "GPU Hot Spot" → <c>gpu_hot_spot</c>); repeated roles on the
/// same instance get <c>…0</c>/<c>…1</c> suffixes in identifier order (SensorKeys
/// convention). Membership and role numbering are decided by the sensors a hardware
/// node <i>exposes</i>, not by their survival: a null-valued reading (MSR/ECE power or
/// NVMe SMART without admin rights) keeps its node's group membership and role slot,
/// so one cycle's read failure never shifts other sensors' keys. Nodes that fail to
/// refresh still occupy their kind's group index; their cross-component fans/voltages
/// slots cannot be reserved (the failed node's sensor set is unknown until the refresh
/// succeeds), so those slots may shift when such a node recovers — the information
/// genuinely does not exist before then.
/// </para>
/// <para>
/// <b>Resilience (ticket #11):</b> the monitor never throws; this collector turns
/// degradation into at-most-one Debug line per condition per process (DebugOnceLogger
/// pattern): monitor unavailable (with the reported reason — VMs/non-admin accounts),
/// no hardware reported, per-hardware refresh failures, per-sensor missing/non-finite/
/// negative values, and enabled-but-absent component groups. Negative non-temperature
/// values are glitches (power/fan/voltage cannot be negative — hwmon policy); negative
/// temperatures are legitimate (cold regions). The <c>collector.components.*</c>
/// toggles are respected per group (config is read once at startup — no hot reload).
/// </para>
/// <para>
/// <b>Thread safety:</b> <see cref="ReadAsync"/> assumes sequential callers — the host's
/// single sampling loop drives all collectors. LHM's <c>Update()</c>/reads run
/// synchronously on that thread (bounded hardware I/O, the same cadence the LHM GUI
/// uses); all per-cycle state is method-local.
/// </para>
/// </summary>
public sealed class LhmCollector : ISensorCollector, IDisposable
{
    /// <summary>Stable collector name.</summary>
    public const string CollectorName = "lhm";

    /// <summary>
    /// Groups whose absence is worth one Debug line when enabled but empty (the
    /// cross-component fans/voltages groups are derived — no dedicated hardware).
    /// </summary>
    private static readonly ComponentGroup[] LoggedOwnGroups =
    [
        ComponentGroup.Cpu,
        ComponentGroup.Gpu,
        ComponentGroup.Motherboard,
        ComponentGroup.Memory,
        ComponentGroup.Storage,
    ];

    private readonly DebugOnceLogger _debugOnce;
    private readonly CollectorOptions _options;
    private readonly IHardwareMonitor _monitor;
    private bool _disposed;

    /// <param name="logger">Collector diagnostics (debug-once policy; see class remarks).</param>
    /// <param name="options">Config snapshot; the per-group component toggles are consulted.</param>
    /// <param name="monitor">Hardware monitor seam (tests inject a fake; production is the Windows-gated <see cref="LhmHardwareMonitor"/>).</param>
    public LhmCollector(ILogger<LhmCollector> logger, CollectorOptions options, IHardwareMonitor monitor)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(monitor);

        _debugOnce = new DebugOnceLogger(logger);
        _options = options;
        _monitor = monitor;
    }

    /// <inheritdoc />
    public string Name => CollectorName;

    /// <inheritdoc />
    public Task<IReadOnlyList<HardwareSensor>> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_disposed)
        {
            return Task.FromResult<IReadOnlyList<HardwareSensor>>([]);
        }

        // Level-1 toggles first: with no relevant group enabled there is nothing to
        // collect — do not even touch the hardware API.
        if (!AnyRelevantGroupEnabled())
        {
            return Task.FromResult<IReadOnlyList<HardwareSensor>>([]);
        }

        if (!_monitor.Open())
        {
            // VMs without sensor drivers and non-admin accounts land here (ticket #11:
            // graceful degradation — one Debug line with the monitor's reason, no spam;
            // the monitor itself does not retry a failed open).
            _debugOnce.Log(
                "lhm:unavailable",
                "LHM: hardware monitor unavailable — {Reason}. No Windows hardware sensors will be collected.",
                _monitor.UnavailableReason ?? "unknown reason");
            return Task.FromResult<IReadOnlyList<HardwareSensor>>([]);
        }

        var hardware = _monitor.Read();
        if (hardware.Count == 0)
        {
            _debugOnce.Log(
                "lhm:no-hardware",
                "LHM: the hardware monitor reported no supported hardware — no sensors collected.");
            return Task.FromResult<IReadOnlyList<HardwareSensor>>([]);
        }

        // Stable instance order: sorted by the hardware's stable identifier (topology),
        // never by enumeration side effects (SensorKeys scheme).
        var ordered = hardware
            .OrderBy(node => node.Identifier, StringComparer.Ordinal)
            .ThenBy(node => node.Name, StringComparer.Ordinal)
            .ToList();

        // Pass 1: per node — structural group membership + emission-ready descriptors
        // (toggle filter, role assignment, value validation). Membership comes from the
        // sensors the node EXPOSES (null values included), not from their survival: a
        // transient read failure must not drop the node from a group and shift the
        // other nodes' indices (review m1 of ticket #3 — same philosophy as hwmon).
        // Known limit (review m2 of ticket #11): LHM *deactivates* sensors on read
        // failure (they vanish from the list entirely — e.g. Intel core VID without
        // admin rights), which membership-by-exposure cannot protect; a node whose
        // sensors are all deactivated drops out of its group for that cycle. hwmon has
        // the same class of exposure via missing files.
        var plans = new List<LhmNodePlan>(ordered.Count);
        for (var position = 0; position < ordered.Count; position++)
        {
            plans.Add(BuildNodePlan(ordered[position], position));
        }

        // Pass 2: instance index per component group — the position of a node within
        // the sorted list of nodes contributing to that group.
        var groupIndices = new Dictionary<ComponentGroup, Dictionary<int, int>>();
        foreach (var plan in plans)
        {
            foreach (var group in plan.Groups)
            {
                if (!groupIndices.TryGetValue(group, out var indices))
                {
                    indices = new Dictionary<int, int>();
                    groupIndices[group] = indices;
                }

                indices[plan.Position] = indices.Count;
            }
        }

        // Pass 3: emit — resolve each descriptor's instance index and build the key.
        var sensors = new List<HardwareSensor>();
        foreach (var plan in plans)
        {
            foreach (var descriptor in plan.Sensors)
            {
                var index = groupIndices[descriptor.Component][plan.Position];
                sensors.Add(new HardwareSensor
                {
                    Key = SensorKeys.Build(descriptor.Component, index, descriptor.Role),
                    Component = descriptor.Component,
                    Type = descriptor.Type,
                    Value = descriptor.Value,
                    Name = descriptor.Name,
                });
            }
        }

        LogAbsentGroups(plans);
        return Task.FromResult<IReadOnlyList<HardwareSensor>>(sensors);
    }

    /// <summary>
    /// Builds one node's plan: structural group membership and the emission-ready
    /// descriptors. Role numbering runs over ALL toggle-enabled candidates (null values
    /// included) so a sensor's role slot survives a cycle in which its value happened
    /// to be unreadable (stability: read success must not shift keys).
    /// </summary>
    private LhmNodePlan BuildNodePlan(MonitorHardware node, int position)
    {
        if (node.UpdateFailed)
        {
            // The node exists but could not be refreshed this cycle. It still occupies
            // its kind's group index (so the OTHER nodes' indices stay stable); its
            // sensors are unknown — logged once per condition.
            _debugOnce.Log(
                $"lhm:update-failed:{node.Identifier}",
                "LHM: hardware '{Name}' ({Identifier}) failed to refresh — its sensors are skipped this cycle.",
                node.Name,
                node.Identifier);

            var ownGroup = ResolveOwnGroup(node.Kind);
            return ownGroup is { } group
                ? new LhmNodePlan(position, [group], [])
                : new LhmNodePlan(position, [], []);
        }

        var groups = new HashSet<ComponentGroup>();
        var candidates = new List<LhmSensorCandidate>();

        // Deterministic sensor order within the node: by the stable sensor identifier.
        foreach (var sensor in node.Sensors.OrderBy(sensor => sensor.Identifier, StringComparer.Ordinal))
        {
            var group = ResolveGroup(node.Kind, sensor.Kind);
            if (group is not { } target)
            {
                continue; // no component group for this sensor kind (defensive)
            }

            groups.Add(target); // structural membership — decided before any value check

            if (!ComponentToggles.IsEnabled(_options, target))
            {
                continue; // level-1 toggle: skip without evaluating the value
            }

            candidates.Add(new LhmSensorCandidate(target, sensor));
        }

        var roles = AssignRoles(candidates);

        var descriptors = new List<LhmSensorDescriptor>(candidates.Count);
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (Validate(candidate.Sensor, out var value))
            {
                descriptors.Add(new LhmSensorDescriptor(
                    candidate.Component,
                    roles[i],
                    ToSensorType(candidate.Sensor.Kind),
                    value,
                    candidate.Sensor.Name));
            }
        }

        return new LhmNodePlan(position, groups.ToList(), descriptors);
    }

    /// <summary>
    /// Assigns the key role of every candidate: the sanitized sensor name, or the
    /// sensor-kind slug when the name sanitizes to nothing. Roles occurring more than
    /// once on the same hardware get a numeric suffix (…0, …1, …) in enumeration order;
    /// unique roles stay bare (SensorKeys role-numbering convention).
    /// </summary>
    private static IReadOnlyList<string> AssignRoles(IReadOnlyList<LhmSensorCandidate> candidates)
    {
        var baseRoles = new string[candidates.Count];
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < candidates.Count; i++)
        {
            var role = SensorKeys.SanitizeRole(candidates[i].Sensor.Name);
            if (role.Length == 0)
            {
                role = KindSlug(candidates[i].Sensor.Kind);
            }

            baseRoles[i] = role;
            counts[role] = counts.GetValueOrDefault(role) + 1;
        }

        var roles = new string[candidates.Count];
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < candidates.Count; i++)
        {
            var role = baseRoles[i];
            if (counts[role] > 1)
            {
                var occurrence = occurrences.GetValueOrDefault(role);
                occurrences[role] = occurrence + 1;
                roles[i] = role + occurrence.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                roles[i] = role;
            }
        }

        return roles;
    }

    /// <summary>
    /// Validates one reading (ticket #11 degradation policy): missing, non-finite or
    /// (for non-temperatures) negative values are glitches — logged once per sensor and
    /// skipped. Negative temperatures are legitimate (cold-region sensors, hwmon policy).
    /// </summary>
    private bool Validate(MonitorSensor sensor, out double value)
    {
        value = 0.0;

        if (sensor.Value is not { } reading)
        {
            _debugOnce.Log(
                $"lhm:novalue:{sensor.Identifier}",
                "LHM: skipping sensor '{Name}' ({Identifier}) — no value reported (access may require admin privileges or driver support, e.g. MSR/ECE power or NVMe SMART).",
                sensor.Name,
                sensor.Identifier);
            return false;
        }

        if (double.IsNaN(reading) || double.IsInfinity(reading))
        {
            _debugOnce.Log(
                $"lhm:nonfinite:{sensor.Identifier}",
                "LHM: skipping sensor '{Name}' ({Identifier}) — non-finite value ({Value}).",
                sensor.Name,
                sensor.Identifier,
                reading);
            return false;
        }

        if (reading < 0.0 && sensor.Kind != MonitorSensorKind.Temperature)
        {
            _debugOnce.Log(
                $"lhm:negative:{sensor.Identifier}",
                "LHM: skipping sensor '{Name}' ({Identifier}) — negative {Kind} value ({Value}).",
                sensor.Name,
                sensor.Identifier,
                sensor.Kind.ToString().ToLowerInvariant(),
                reading);
            return false;
        }

        value = reading;
        return true;
    }

    /// <summary>
    /// One Debug line per ENABLED component group that no hardware node contributed to
    /// (ticket #11: "log which sensors are unavailable and why" — on VMs whole groups
    /// are routinely absent; the reason is the missing hardware itself).
    /// </summary>
    private void LogAbsentGroups(IReadOnlyList<LhmNodePlan> plans)
    {
        foreach (var group in LoggedOwnGroups)
        {
            if (!ComponentToggles.IsEnabled(_options, group) || plans.Any(plan => plan.Groups.Contains(group)))
            {
                continue;
            }

            _debugOnce.Log(
                $"lhm:no-hardware:{group.ToKey()}",
                "LHM: no {Group} sensors contributed this cycle — the hardware is absent or reports nothing collectible (common on a VM).",
                group.ToKey());
        }
    }

    private bool AnyRelevantGroupEnabled() =>
        LoggedOwnGroups.Any(group => ComponentToggles.IsEnabled(_options, group))
        || ComponentToggles.IsEnabled(_options, ComponentGroup.Fans)
        || ComponentToggles.IsEnabled(_options, ComponentGroup.Voltages);

    /// <summary>The group a hardware kind's temperature/power sensors belong to.</summary>
    private static ComponentGroup? ResolveOwnGroup(MonitorHardwareKind kind) => kind switch
    {
        MonitorHardwareKind.Cpu => ComponentGroup.Cpu,
        MonitorHardwareKind.Gpu => ComponentGroup.Gpu,
        MonitorHardwareKind.Motherboard or MonitorHardwareKind.SuperIO => ComponentGroup.Motherboard,
        MonitorHardwareKind.Memory => ComponentGroup.Memory,
        MonitorHardwareKind.Storage => ComponentGroup.Storage,
        _ => null,
    };

    /// <summary>
    /// Component group for one sensor: fans and voltages are cross-component groups
    /// (hwmon precedent — those groups exist exactly for that); temperature/power land
    /// in the hardware kind's own group.
    /// </summary>
    private static ComponentGroup? ResolveGroup(MonitorHardwareKind kind, MonitorSensorKind sensorKind) => sensorKind switch
    {
        MonitorSensorKind.Fan => ComponentGroup.Fans,
        MonitorSensorKind.Voltage => ComponentGroup.Voltages,
        _ => ResolveOwnGroup(kind),
    };

    private static SensorType ToSensorType(MonitorSensorKind kind) => kind switch
    {
        MonitorSensorKind.Temperature => SensorType.Temperature,
        MonitorSensorKind.Power => SensorType.Power,
        MonitorSensorKind.Fan => SensorType.Fan,
        MonitorSensorKind.Voltage => SensorType.Voltage,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown sensor kind."),
    };

    private static string KindSlug(MonitorSensorKind kind) => kind switch
    {
        MonitorSensorKind.Temperature => "temperature",
        MonitorSensorKind.Power => "power",
        MonitorSensorKind.Fan => "fan",
        MonitorSensorKind.Voltage => "voltage",
        _ => "sensor",
    };

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _monitor.Close();
    }

    /// <summary>One node's contribution to a sampling cycle: its position in the sorted
    /// hardware order, the component groups it structurally contributes to, and the
    /// emission-ready sensor descriptors.</summary>
    private sealed record LhmNodePlan(int Position, IReadOnlyList<ComponentGroup> Groups, IReadOnlyList<LhmSensorDescriptor> Sensors);

    /// <summary>One toggle-enabled sensor candidate awaiting role assignment and value validation.</summary>
    private sealed record LhmSensorCandidate(ComponentGroup Component, MonitorSensor Sensor);

    /// <summary>An emission-ready sensor: role/type/value/name, keyed with the node's
    /// instance index in pass 3.</summary>
    private sealed record LhmSensorDescriptor(ComponentGroup Component, string Role, SensorType Type, double Value, string Name);
}
