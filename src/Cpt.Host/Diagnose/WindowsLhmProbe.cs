using System.Globalization;
using Cpt.Collectors.Windows;
using Cpt.Core.Sensors;

namespace Cpt.Host.Diagnose;

/// <summary>
/// Windows hardware-sensor probe for the diagnose report (ticket #46): reports whether the
/// LibreHardwareMonitor API can be opened (the gated <see cref="LhmHardwareMonitor"/> in
/// production — never throws, degrades with its reported reason on VMs/non-admin accounts)
/// and, when it opens, which hardware nodes expose readable power sensors — plus the sensor
/// keys the LHM collector would publish from them.
/// <para>
/// <b>The key derivation mirrors <c>LhmCollector</c>'s power path exactly</b> (duplicated
/// standalone in this area per the ownership boundary, so the dry-run keys cannot drift from
/// the collector — ticket #45's power-only cut included): hardware sorted by stable
/// identifier (then name), POWER sensors sorted by identifier, roles = sanitized power
/// sensor names (kind slug when the name sanitizes to nothing) with occurrence suffixes for
/// repeated roles on the same hardware — assigned over the node's power sensors only (the
/// collector's post-#45 candidate set), per-group instance indices over the nodes
/// contributing to the same group, membership decided by the POWER sensors a node EXPOSES
/// (null-valued readings included — read success must not shift keys), refresh-failed nodes
/// keeping their kind's group index. Power values follow the collector's validation
/// (finite, non-negative; negative power is a glitch).
/// </para>
/// <para>
/// Scope: power sensors only — mirroring the collector's power-only cut (ticket #45):
/// temperature/fan/voltage sensors are no longer collected, so they affect neither the keys
/// nor the index computation (the monitor seam keeps reporting every LHM sensor kind; the
/// cut lives in the collectors). The monitor seam is opened/closed by this probe (diagnose
/// is one-shot — the handles are released right after the read).
/// </para>
/// <para>
/// <b>All-zero groups (ticket #53 F5):</b> a node whose every power sensor reads exactly
/// 0.0 is flagged in its detail line (and counted in the verdict) instead of being presented
/// as ordinary readable data — the shape of a zero-filled read failure (LHM reports 0 W for
/// reads that failed; the known cases are an absent PawnIO ring0 driver, and one installed
/// but inaccessible to a non-elevated process (#77, machine-proved), either of which
/// fabricates CPU-side readings). The dry-run keys stay (diagnostic quality, not behavior:
/// the collector would publish them today — suppression is the plausibility guard's
/// decision, #53 F2a). The flag never blames definitively (#56): the elevation mention is
/// the hedged hint inside ZeroFilledDetail (#77) — a possibility to test, not an accusation.
/// </para>
/// </summary>
public sealed class WindowsLhmProbe : IDiagnoseProbe
{
    private readonly IHardwareMonitor _monitor;

    /// <param name="monitor">Hardware monitor seam (tests inject a fake; production is the Windows-gated <see cref="LhmHardwareMonitor"/>).</param>
    public WindowsLhmProbe(IHardwareMonitor monitor)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        _monitor = monitor;
    }

    /// <inheritdoc />
    public string SectionTitle => "Windows hardware sensors (LibreHardwareMonitor)";

    /// <inheritdoc />
    public Task<DiagnoseSection> ProbeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        DiagnoseSection section;
        try
        {
            if (!_monitor.Open())
            {
                var reason = _monitor.UnavailableReason ?? "unknown reason";
                section = new DiagnoseSection(
                    SectionTitle,
                    $"LibreHardwareMonitor is unavailable — {reason}. No Windows hardware sensors will be collected " +
                    "(VMs without sensor drivers and non-admin accounts are the common cases).",
                    []);
            }
            else
            {
                section = BuildSection(_monitor.Read());
            }
        }
        finally
        {
            // One-shot diagnosis: release the hardware handles right after the read —
            // on every path (Close is idempotent and resets the monitor per the seam
            // contract; a failed open leaves nothing to release, and Close is a no-op).
            _monitor.Close();
        }

        return Task.FromResult(section);
    }

    private DiagnoseSection BuildSection(IReadOnlyList<MonitorHardware> hardware)
    {
        if (hardware.Count == 0)
        {
            return new DiagnoseSection(
                SectionTitle,
                "LibreHardwareMonitor opened but reported no supported hardware — no Windows hardware sensors (common on a VM).",
                []);
        }

        // Stable instance order: sorted by the hardware's stable identifier (topology),
        // never by enumeration side effects (collector rule — SensorKeys scheme).
        var ordered = hardware
            .OrderBy(node => node.Identifier, StringComparer.Ordinal)
            .ThenBy(node => node.Name, StringComparer.Ordinal)
            .ToList();

        // Pass 1: per-node facts — exposed sensors (identity-ordered), roles, group membership.
        var plans = new List<NodePlan>(ordered.Count);
        for (var position = 0; position < ordered.Count; position++)
        {
            plans.Add(BuildNodePlan(ordered[position], position));
        }

        // Pass 2: per-group instance indices — position among the nodes contributing to the
        // same group (membership by EXPOSED POWER sensors, refresh-failed nodes included;
        // collector rule).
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

        // Pass 3: source lines — nodes exposing power sensors (readable → keys).
        var sources = new List<DiagnoseSource>();
        var powerNodes = 0;
        var readableNodes = 0;
        var allZeroNodes = 0;
        // #53 F5 / #77: the PawnIO signal is read once per probe. A definitive FALSE drives
        // the definitive fabrication wording; TRUE enables the hedged elevation hint (#77 —
        // the installed-but-inaccessible case); null = unknown — no claim either way.
        var ring0DriverInstalled = _monitor.Ring0DriverInstalled;
        foreach (var plan in plans)
        {
            if (plan.PowerSensors.Count == 0 && !plan.UpdateFailed)
            {
                continue; // node exposes no power sensors — nothing power-related to report
            }

            if (plan.UpdateFailed)
            {
                sources.Add(new DiagnoseSource(
                    NodeLabel(plan.Node),
                    DiagnoseSourceStatus.Unavailable,
                    "the hardware failed to refresh this cycle — its sensors are unknown (driver failure).",
                    []));
                continue;
            }

            powerNodes++;
            var keys = new List<string>();
            var ownGroup = ResolveOwnGroup(plan.Node.Kind);
            if (ownGroup is not { } targetGroup)
            {
                // Defensive: a power sensor on hardware without a component group cannot be
                // keyed (the production monitor filters such kinds out entirely).
                continue;
            }

            foreach (var sensor in plan.PowerSensors)
            {
                if (sensor.Sensor.Value is not { } value || double.IsNaN(value) || double.IsInfinity(value) || value < 0.0)
                {
                    continue; // missing/non-finite/negative — the collector's glitch rule
                }

                keys.Add(SensorKeys.Build(targetGroup, groupIndices[targetGroup][plan.Position], sensor.Role));
            }

            // #53 F5: every exposed power sensor reads exactly 0.0 — the shape of a
            // zero-filled read failure, not an ordinary measurement (see ZeroFilledDetail).
            // Strict reading of the issue's definition: a null/glitching sensor did not
            // "read exactly 0.0", so a mixed node is not all-zero.
            var allZero = plan.PowerSensors.All(sensor => sensor.Sensor.Value is { } reading && reading == 0.0);

            if (keys.Count > 0)
            {
                readableNodes++;
                if (allZero)
                {
                    allZeroNodes++;
                }

                sources.Add(new DiagnoseSource(
                    NodeLabel(plan.Node),
                    DiagnoseSourceStatus.Readable,
                    allZero
                        ? ZeroFilledDetail(plan.Node.Kind, keys.Count, ring0DriverInstalled)
                        : $"{keys.Count.ToString(CultureInfo.InvariantCulture)} power sensor(s) readable.",
                    keys));
            }
            else
            {
                sources.Add(new DiagnoseSource(
                    NodeLabel(plan.Node),
                    DiagnoseSourceStatus.PresentNotReadable,
                    $"{plan.PowerSensors.Count.ToString(CultureInfo.InvariantCulture)} power sensor(s) exposed but no readable value " +
                    "(MSR/ECE power typically requires admin privileges; driver support varies).",
                    []));
            }
        }

        // #53 F5: the verdict carries the all-zero count too — the one-line summary must
        // not present fabricated zeros as ordinary readable data even when skimmed.
        var allZeroNote = allZeroNodes > 0
            ? $" ({allZeroNodes.ToString(CultureInfo.InvariantCulture)} all-zero — suspect zero-filled readings)"
            : string.Empty;
        var verdict = $"LibreHardwareMonitor opened — {hardware.Count.ToString(CultureInfo.InvariantCulture)} hardware node(s) reported, " +
            $"{powerNodes.ToString(CultureInfo.InvariantCulture)} expose power sensors, {readableNodes.ToString(CultureInfo.InvariantCulture)} readable{allZeroNote}.";
        return new DiagnoseSection(SectionTitle, verdict, sources);
    }

    /// <summary>
    /// The detail line for a node whose every power sensor reads exactly 0.0 (ticket #53
    /// F5). Such a node is suspicious, not ordinary readable data: LHM zero-fills failed
    /// reads — the known cases being an absent PawnIO ring0 driver, and one installed but
    /// inaccessible to a non-elevated process (#77, machine-proved), either of which makes
    /// every CPU-side reading come back as a fabricated 0 W. The dry-run keys stay (the
    /// collector would publish them — suppression is the plausibility guard's decision,
    /// #53 F2a); the flag lives in the report text.
    /// <para>
    /// Wording is definitive ONLY when detection says the driver is definitively absent
    /// (<c>Ring0DriverInstalled == false</c>) AND the node is CPU-side: GPU power rides
    /// the user-mode ADL/NVAPI paths, which PawnIO's absence does not affect (the same
    /// scoping as the collector's warn-once warning). Otherwise the wording stays at
    /// "suspect" — the zeros could also be genuine. #77 adds ONE hedged hint on top of the
    /// suspect wording, only when the node is CPU-side AND detection says the driver IS
    /// installed (<c>== true</c>): the Dec 29 machine session (#53) proved that the PawnIO
    /// device denies non-elevated opens, so a normally-launched CPT zero-fills CPU-side
    /// reads even with the driver installed. The hint stays hedged — #56's
    /// never-blame-definitively philosophy: a possibility to test ("may be denied",
    /// "try running elevated"), never a definitive claim. Detection UNKNOWN (<c>null</c>)
    /// adds nothing — "installed" is not known then, and the suspect wording stands.
    /// </para>
    /// </summary>
    private static string ZeroFilledDetail(MonitorHardwareKind kind, int readableCount, bool? ring0DriverInstalled)
    {
        var count = readableCount.ToString(CultureInfo.InvariantCulture);
        if (kind == MonitorHardwareKind.Cpu && ring0DriverInstalled == false)
        {
            return $"all {count} power sensor(s) read exactly 0.0 W — the readings are fabricated, not measured: " +
                "the PawnIO ring0 driver is not installed, and LHM zero-fills failed CPU-side reads. " +
                "Install PawnIO (https://pawnio.eu) or run the LibreHardwareMonitor GUI once to be prompted.";
        }

        // #77: the installed-but-inaccessible case (machine-proved, #53 Dec 29 session): the
        // device's security descriptor denies non-elevated opens, so the zeros persist even
        // though the registry says the driver is healthy. Hedged by design (#56): CPU-side
        // nodes only, and only when detection actually says INSTALLED (null = unknown —
        // "installed" is not known then).
        var elevationHint = kind == MonitorHardwareKind.Cpu && ring0DriverInstalled == true
            ? " The PawnIO driver is installed — but if this process is non-elevated, access " +
              "to the device may be denied: try running CPT elevated."
            : string.Empty;

        return $"all {count} power sensor(s) read exactly 0.0 W — suspect zero-filled readings, not measured 0 W: " +
            "a failed read can surface as 0 W instead of failing (a known case is an absent PawnIO ring0 " +
            "driver, which zero-fills CPU-side reads)." +
            elevationHint +
            " Verify with the LibreHardwareMonitor GUI.";
    }

    /// <summary>
    /// Builds one node's plan: role assignment (collector rule — sanitized name, kind slug
    /// fallback, occurrence suffixes for repeats) over the node's POWER sensors only (the
    /// collector's post-#45 candidate set), and structural group membership: a node
    /// contributes its kind's own group exactly when it exposes a power sensor (null values
    /// included — decided before any value check). No other sensor kind is collected
    /// anymore (ticket #45), so temperature/fan/voltage-only nodes contribute to no group.
    /// Refresh-failed nodes contribute their kind's own group (collector rule — keeps the
    /// other nodes' indices stable; a kind without a power group contributes nothing).
    /// </summary>
    private static NodePlan BuildNodePlan(MonitorHardware node, int position)
    {
        if (node.UpdateFailed)
        {
            var ownGroup = ResolveOwnGroup(node.Kind);
            return new NodePlan(node, position, ownGroup is { } group ? [group] : [], [], UpdateFailed: true);
        }

        // Deterministic sensor order within the node: by the stable sensor identifier.
        var sensors = node.Sensors.OrderBy(sensor => sensor.Identifier, StringComparer.Ordinal).ToList();

        // Collector structure (post-#45): ResolveGroup yields a target only for POWER
        // sensors — everything else (temperature, fan, voltage, …) is no longer collected
        // and contributes to no group. The candidates feed AssignRoles: role numbering must
        // count power sensors only (a same-named temperature sensor must not shift a power
        // sensor's role slot).
        var groups = new HashSet<ComponentGroup>();
        var candidates = new List<MonitorSensor>();
        foreach (var sensor in sensors)
        {
            var group = ResolveGroup(node.Kind, sensor.Kind);
            if (group is not { } target)
            {
                continue; // no component group for this sensor kind (post-#45: non-power sensors)
            }

            groups.Add(target); // structural membership — decided before any value check
            candidates.Add(sensor);
        }

        var roles = AssignRoles(candidates);
        var powerSensors = new List<PowerSensorFact>(candidates.Count);
        for (var i = 0; i < candidates.Count; i++)
        {
            powerSensors.Add(new PowerSensorFact(roles[i], candidates[i]));
        }

        return new NodePlan(node, position, groups.ToList(), powerSensors, UpdateFailed: false);
    }

    /// <summary>
    /// Role assignment — mirrors LhmCollector.AssignRoles over the node's POWER sensors
    /// only (the collector's post-#45 candidate set): sanitized sensor name (kind slug when
    /// the name sanitizes to nothing); repeated roles on the same hardware get
    /// <c>…0</c>/<c>…1</c> suffixes in enumeration order; unique roles stay bare.
    /// </summary>
    private static string[] AssignRoles(IReadOnlyList<MonitorSensor> sensors)
    {
        var baseRoles = new string[sensors.Count];
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < sensors.Count; i++)
        {
            var role = SensorKeys.SanitizeRole(sensors[i].Name);
            if (role.Length == 0)
            {
                role = KindSlug(sensors[i].Kind);
            }

            baseRoles[i] = role;
            counts[role] = counts.GetValueOrDefault(role) + 1;
        }

        var roles = new string[sensors.Count];
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < sensors.Count; i++)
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

    /// <summary>The group a hardware kind's power sensors belong to. Memory has no
    /// power source (ticket #45: LHM's DIMM sensors are temperature-only) → null.</summary>
    private static ComponentGroup? ResolveOwnGroup(MonitorHardwareKind kind) => kind switch
    {
        MonitorHardwareKind.Cpu => ComponentGroup.Cpu,
        MonitorHardwareKind.Gpu => ComponentGroup.Gpu,
        MonitorHardwareKind.Motherboard or MonitorHardwareKind.SuperIO => ComponentGroup.Motherboard,
        MonitorHardwareKind.Storage => ComponentGroup.Storage,
        _ => null, // Memory and any future kind: no power sensors to collect (ticket #45)
    };

    /// <summary>
    /// Component group for one sensor: power only (ticket #45 cut) — the sensor lands in
    /// its hardware kind's own group; every other sensor kind (temperature, fan, voltage,
    /// …) is no longer collected.
    /// </summary>
    private static ComponentGroup? ResolveGroup(MonitorHardwareKind kind, MonitorSensorKind sensorKind) =>
        sensorKind == MonitorSensorKind.Power ? ResolveOwnGroup(kind) : null;

    /// <summary>Role fallback for sensors whose name sanitizes to nothing. Only power
    /// sensors are collected (ticket #45); the defensive arm keeps the seam's other
    /// kinds renderable should the cut ever be revisited.</summary>
    private static string KindSlug(MonitorSensorKind kind) => kind switch
    {
        MonitorSensorKind.Power => "power",
        _ => "sensor",
    };

    private static string NodeLabel(MonitorHardware node) =>
        node.Identifier.Length > 0 ? $"{node.Name} ({node.Identifier})" : node.Name;

    private sealed record NodePlan(
        MonitorHardware Node,
        int Position,
        IReadOnlyList<ComponentGroup> Groups,
        IReadOnlyList<PowerSensorFact> PowerSensors,
        bool UpdateFailed);

    private sealed record PowerSensorFact(string Role, MonitorSensor Sensor);
}
