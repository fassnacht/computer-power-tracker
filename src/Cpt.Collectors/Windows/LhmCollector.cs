using System.Globalization;
using Cpt.Collectors.Linux;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Microsoft.Extensions.Logging;

namespace Cpt.Collectors.Windows;

/// <summary>
/// Windows hardware POWER sensors via LibreHardwareMonitorLib (ticket #11; power-only
/// cut, ticket #45), read through the <see cref="IHardwareMonitor"/> seam: CPU power
/// (MSR/ECE where the driver allows), GPU (NVIDIA/AMD/Intel) power, motherboard power
/// (the Super I/O chips LHM reports as motherboard sub-hardware) and NVMe/SATA power
/// where SMART is accessible.
/// <para>
/// <b>Hardware → component group mapping</b> (power sensors only — ticket #45 cut the
/// temperature/fan/voltage emission; the seam keeps reporting every LHM sensor kind,
/// the cut happens here):
/// <list type="table">
/// <listheader><term>LHM hardware kind / sensor</term><description>component group</description></listheader>
/// <item><term>CPU power</term><description><c>cpu</c></description></item>
/// <item><term>GPU power</term><description><c>gpu</c></description></item>
/// <item><term>mainboard/Super I/O power</term><description><c>motherboard</c></description></item>
/// <item><term>storage power</term><description><c>storage</c></description></item>
/// <item><term>memory</term><description>— no power source: LHM's DIMM sensors are
/// temperature-only, so the (now removed) memory group has nothing to contribute</description></item>
/// </list>
/// All other LHM sensor kinds (temperature, fan, voltage, clock, load, control, …) are
/// no longer collected (ticket #45: the product is power telemetry).
/// </para>
/// <para>
/// <b>Keys:</b> instance indices run per component group over the hardware nodes that
/// structurally contribute to it, sorted by their stable LHM identifier
/// (<c>/intelcpu/0</c>, <c>/gpu-nvidia/1</c>, <c>/lpc/nct6779d/0</c>, …) — the Windows
/// analogue of the Linux collectors' sorted-device-path order. Roles are the sanitized
/// LHM sensor names (e.g. "CPU Package" → <c>cpu_package</c>); repeated roles on the
/// same instance get <c>…0</c>/<c>…1</c> suffixes in identifier order (SensorKeys
/// convention). Membership and role numbering are decided by the power sensors a
/// hardware node <i>exposes</i>, not by their survival: a null-valued reading (MSR/ECE
/// power or NVMe SMART without admin rights) keeps its node's group membership and role
/// slot, so one cycle's read failure never shifts other sensors' keys. Nodes that fail
/// to refresh still occupy their kind's group index (their sensor set is unknown until
/// the refresh succeeds — the known review-m2 limit).
/// </para>
/// <para>
/// <b>Resilience (ticket #11):</b> the monitor never throws; this collector turns
/// degradation into at-most-one Debug line per condition per process (DebugOnceLogger
/// pattern): monitor unavailable (with the reported reason — VMs/non-admin accounts),
/// no hardware reported, per-hardware refresh failures, per-sensor missing/non-finite/
/// negative values, and enabled-but-absent component groups. Negative power values are
/// glitches (power draw cannot be negative — ticket #45; the pre-cut temperature
/// exception is gone with the non-power sensors). The <c>collector.components.*</c>
/// toggles are respected per group (config is read once at startup — no hot reload).
/// Driver health (ticket #53): when the PawnIO ring0 driver — LibreHardwareMonitor's
/// ring0 dependency for CPU-side sensors — is definitively absent while cpu hardware is
/// collected, one Warning line (once per process) explains the fabricated-0 W consequence
/// and the install remedy; warn-only, sensors are never suppressed. Device-level
/// complement (ticket #79): when the registry says installed/unknown but the DEVICE probe
/// (<see cref="IHardwareMonitor.ProbeRing0DeviceAccess"/>) finds this process denied — the
/// elevation case proven on the #53 machine session — or the device missing despite the
/// registry, cause-specific Warning lines (once per process each) explain the consequence
/// and the remedy (run elevated / check the driver is loaded). The new warnings' registry
/// gates are exact complements of the F1 warning's (mutually exclusive — at most one
/// driver-health warning fires per state), and indeterminate probe outcomes never warn
/// (fail-open).
/// </para>
/// <para>
/// <b>WMI fallback (ticket #36):</b> when the monitor cannot open AT ALL (the
/// <c>lhm:unavailable</c> case — VMs, locked-down systems, Secure Boot restrictions),
/// the collector would hand the operator nothing; the fallback asks WMI for the basic
/// identity (CPU model, OS name — seam: <see cref="IWmiSystemInfo"/>) and logs it once
/// per process at Information level, visible at the default log level. Identity only —
/// no sensors are published (WMI has no power source; the product is power-only), the
/// trigger is the <c>Open()</c> failure ONLY (the "opens fine, reads 0" PawnIO case is
/// #53's driver-health warning, not this), and a WMI failure degrades silently.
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
    /// Groups whose absence is worth one Debug line when enabled but empty. (Memory is
    /// gone with ticket #45's power-only cut: LHM's DIMM sensors are temperature-only,
    /// so no power collector can ever contribute to a memory group.)
    /// </summary>
    private static readonly ComponentGroup[] LoggedOwnGroups =
    [
        ComponentGroup.Cpu,
        ComponentGroup.Gpu,
        ComponentGroup.Motherboard,
        ComponentGroup.Storage,
    ];

    private readonly DebugOnceLogger _debugOnce;
    private readonly WarningOnceLogger _warningOnce;
    private readonly ILogger<LhmCollector> _logger;
    private readonly CollectorOptions _options;
    private readonly IHardwareMonitor _monitor;
    private readonly IWmiSystemInfo _wmiSystemInfo;
    private bool _wmiFallbackAttempted;
    private bool _disposed;

    /// <param name="logger">Collector diagnostics (debug-once policy; see class remarks).</param>
    /// <param name="options">Config snapshot; the per-group component toggles are consulted.</param>
    /// <param name="monitor">Hardware monitor seam (tests inject a fake; production is the Windows-gated <see cref="LhmHardwareMonitor"/>).</param>
    /// <param name="wmiSystemInfo">WMI basic-system-info seam for the ticket #36 fallback (tests inject a fake; production is the OS-gated <see cref="WmiSystemInfo"/>).</param>
    public LhmCollector(ILogger<LhmCollector> logger, CollectorOptions options, IHardwareMonitor monitor, IWmiSystemInfo wmiSystemInfo)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(monitor);
        ArgumentNullException.ThrowIfNull(wmiSystemInfo);

        _debugOnce = new DebugOnceLogger(logger);
        _warningOnce = new WarningOnceLogger(logger);
        _logger = logger;
        _options = options;
        _monitor = monitor;
        _wmiSystemInfo = wmiSystemInfo;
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

            // Ticket #36: the WMI fallback — basic system info instead of nothing.
            LogWmiFallbackSystemInfoOnce();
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

        // Ticket #53: check the PawnIO driver health BEFORE the fabricated-0 W CPU
        // readings flow downstream (warn-only — the sensors are published either way).
        WarnIfRing0DriverAbsent(hardware);

        // Ticket #79: the device-level complement — an installed/unknown-but-inaccessible
        // device (the #53 machine session's elevation case, or registered-but-not-loaded)
        // fabricates the same 0 W; same warn-only placement, mutually exclusive gating.
        WarnIfRing0DeviceInaccessible(hardware);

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
                    Type = SensorType.Power, // power-only cut (ticket #45): LHM emits power sensors only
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
    /// negative values are glitches — logged once per sensor and skipped. Power draw
    /// cannot be negative (ticket #45 power-only cut: the pre-cut temperature exception
    /// is gone with the non-power sensors).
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

        if (reading < 0.0)
        {
            _debugOnce.Log(
                $"lhm:negative:{sensor.Identifier}",
                "LHM: skipping sensor '{Name}' ({Identifier}) — negative power value ({Value}).",
                sensor.Name,
                sensor.Identifier,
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

    /// <summary>
    /// Ticket #53 (F1): LibreHardwareMonitor ≥ 0.9.5 reads CPU-side sensors (AMD Zen
    /// MSR/SMN, Intel MSR) through the PawnIO ring0 kernel driver — when the driver is
    /// definitively absent, LHM zero-fills those reads and CPT would publish fabricated
    /// 0 W CPU power as real measurements (the estimation counts them too). Warn once
    /// per process — at Warning level, the operator must see it without debug logging —
    /// when detection says ABSENT and the cpu group is enabled with CPU hardware present:
    /// gpu power rides the user-mode ADL/NVAPI paths and is unaffected by PawnIO's absence,
    /// so the warning is scoped to the group whose readings the missing driver fabricates.
    /// WARN-ONLY: sensors are never suppressed here — an installed-but-blocked driver must
    /// not silently drop sensors (plausibility guarding is F2a/upstream territory), and
    /// detection uncertainty (<c>null</c> = unknown/not-applicable) never warns.
    /// </summary>
    private void WarnIfRing0DriverAbsent(IReadOnlyList<MonitorHardware> hardware)
    {
        if (_monitor.Ring0DriverInstalled != false
            || !ComponentToggles.IsEnabled(_options, ComponentGroup.Cpu)
            || !hardware.Any(node => node.Kind == MonitorHardwareKind.Cpu))
        {
            return;
        }

        _warningOnce.Log(
            "lhm:pawnio-absent",
            "LHM: the PawnIO ring0 driver is not installed — CPU power readings will be 0 W or unavailable (LibreHardwareMonitor reads CPU-side sensors through it). Install PawnIO (https://pawnio.eu) or run the LibreHardwareMonitor GUI once to be prompted; GPU power is unaffected.");
    }

    /// <summary>
    /// Ticket #79: the device-level complement to the F1 warning above. The registry check
    /// (<see cref="IHardwareMonitor.Ring0DriverInstalled"/>) cannot see two states that both
    /// fabricate 0 W CPU readings: (a) the driver is installed/unknown but its DEVICE denies
    /// this process — the elevation case proven on the #53 machine session (the non-elevated
    /// open FAILED, the elevated open succeeded with the same driver) — and (b) the driver is
    /// registered but NOT loaded (device absent: service stopped, boot-blocked — the #53
    /// session's "no <c>*pawnio*</c> service yet device loaded" mystery shows these states are
    /// not self-evident). The probe (<see cref="IHardwareMonitor.ProbeRing0DeviceAccess"/>)
    /// opens the device exactly like the bundled LHM does and classifies the outcome; one
    /// Warning per cause (cause-specific wording, same warn-once channel), warn-only —
    /// sensors are never suppressed (the F2a plausibility guard is the broader backstop).
    /// <para>
    /// Gating — mutually exclusive with the F1 warning BY CONSTRUCTION (at most one
    /// driver-health warning fires per registry/probe state): the cpu scoping mirrors F1
    /// (gpu power rides the user-mode ADL/NVAPI paths; the warning only fires where
    /// fabricated readings would actually be published), the registry gate is F1's exact
    /// complement (F1 owns definitively-absent — install guidance; this owns installed/
    /// unknown), and <see cref="Ring0DeviceAccess.Unknown"/>/
    /// <see cref="Ring0DeviceAccess.NotApplicable"/> never warn (fail-open: never warn on
    /// ambiguity). Deliberate ruling: Absent with an UNKNOWN registry does not warn — the
    /// cause-specific wording claims "registered as installed", a claim that needs the
    /// positive registry signal (F1's philosophy: never warn on an unknown detection).
    /// </para>
    /// </summary>
    private void WarnIfRing0DeviceInaccessible(IReadOnlyList<MonitorHardware> hardware)
    {
        if (!ComponentToggles.IsEnabled(_options, ComponentGroup.Cpu)
            || !hardware.Any(node => node.Kind == MonitorHardwareKind.Cpu))
        {
            return;
        }

        var installed = _monitor.Ring0DriverInstalled;
        if (installed == false)
        {
            return; // F1's territory (registry says definitively absent) — its warning owns that case
        }

        var access = _monitor.ProbeRing0DeviceAccess();
        if (access == Ring0DeviceAccess.Denied)
        {
            // installed is true or null here: the device EXISTS and this token is denied —
            // actionable on its own, whatever the registry says (the registry state only
            // changes the premise's wording, never the remedy).
            _warningOnce.Log(
                "lhm:pawnio-device-denied",
                "LHM: the PawnIO device exists but this process cannot open it (access denied) — CPU power readings will be 0 W or unavailable. The device typically denies non-elevated (UAC-filtered) processes: run CPT elevated (as administrator) to collect CPU-side sensors; GPU power is unaffected. Details: https://github.com/fassnacht/computer-power-tracker#windows-cpu-power-sensors-need-the-pawnio-driver");
        }
        else if (access == Ring0DeviceAccess.Absent && installed == true)
        {
            // Registry positively says installed, the device probe says no device: registered
            // but not loaded/stopped/blocked. (installed == null + Absent: no positive
            // "should be there" signal to contradict — deliberate fail-open, see remarks.)
            _warningOnce.Log(
                "lhm:pawnio-device-not-loaded",
                "LHM: the PawnIO driver is registered as installed, but its device is not present (no device found) — CPU power readings will be 0 W or unavailable. The driver is likely not loaded (service stopped, or blocked during boot): check the PawnIO service/driver state, or reboot after (re)installing PawnIO; GPU power is unaffected.");
        }

        // Accessible / NotApplicable / Unknown: nothing to report (Unknown = fail-open;
        // Absent with an unknown registry: deliberate fail-open — see remarks).
    }

    /// <summary>
    /// Ticket #36: the WMI fallback for basic system info. When the LHM monitor cannot
    /// open at all (the <c>lhm:unavailable</c> case — VMs, locked-down systems, Secure
    /// Boot restrictions), the collector would otherwise hand the operator nothing; this
    /// asks WMI for the basic identity (CPU model, OS name — seam: <see cref="IWmiSystemInfo"/>)
    /// and logs it ONCE per process at Information level — visible at the default log
    /// level, where the Debug <c>lhm:unavailable</c> line is not.
    /// <para>
    /// Scope boundaries (ticket #36 + the #53 scope note): identity ONLY — the fallback
    /// publishes NO sensors. WMI has no CPU power source and the product is power-only
    /// (#45), so there is no honest telemetry to fall back to; identity is not a sensor
    /// value either. Publishing nothing keeps the key space free of collisions with the
    /// LHM collector and leaves the estimate untouched. The trigger is the <c>Open()</c>
    /// failure ONLY — the "opens fine, reads 0" failure mode (absent PawnIO driver, #53)
    /// is the driver-health warning's territory, not this.
    /// </para>
    /// <para>
    /// Degradation: the seam never throws; a WMI failure (or a non-Windows host) degrades
    /// to <c>null</c> — then this logs NOTHING extra (the Debug <c>lhm:unavailable</c>
    /// line remains the only report), and a partially reported identity logs only the
    /// reported parts (never a fabricated value). The query runs at most once per
    /// process, outcome included: the identity is static and a WMI failure is persistent
    /// (the same no-retry rationale as the monitor's failed open).
    /// </para>
    /// </summary>
    private void LogWmiFallbackSystemInfoOnce()
    {
        if (_wmiFallbackAttempted)
        {
            return;
        }

        _wmiFallbackAttempted = true;

        var snapshot = _wmiSystemInfo.Read(); // never throws; null = WMI unavailable
        if (snapshot is not { } info
            || (string.IsNullOrWhiteSpace(info.CpuModel) && string.IsNullOrWhiteSpace(info.OsName)))
        {
            return; // degrade silently — nothing honest to report
        }

        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(info.CpuModel))
        {
            parts.Add($"CPU '{info.CpuModel.Trim()}'");
        }

        if (!string.IsNullOrWhiteSpace(info.OsName))
        {
            parts.Add($"operating system '{info.OsName.Trim()}'");
        }

        _logger.LogInformation(
            "LHM: hardware monitor unavailable — {Reason}. Basic system info via the WMI fallback: {SystemInfo}. No Windows hardware sensors will be collected.",
            _monitor.UnavailableReason ?? "unknown reason",
            string.Join(", ", parts));
    }

    private bool AnyRelevantGroupEnabled() =>
        LoggedOwnGroups.Any(group => ComponentToggles.IsEnabled(_options, group));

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

    /// <summary>An emission-ready sensor: role/value/name, keyed with the node's
    /// instance index in pass 3. No type field — every collected sensor is power
    /// (ticket #45).</summary>
    private sealed record LhmSensorDescriptor(ComponentGroup Component, string Role, double Value, string Name);
}
