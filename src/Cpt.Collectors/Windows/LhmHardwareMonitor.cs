using System.Runtime.CompilerServices;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.PawnIo;

namespace Cpt.Collectors.Windows;

/// <summary>
/// Production <see cref="IHardwareMonitor"/> on top of LibreHardwareMonitorLib
/// (ticket #11): opens LHM's <c>Computer</c> with the categories in ticket scope
/// (motherboard + Super I/O, CPU, GPU, memory, storage), refreshes every hardware node
/// per <see cref="Read"/> (LHM does not self-update — consumers drive <c>Update()</c>,
/// exactly like the LHM GUI's update visitor does) and maps the tree — including
/// <c>SubHardware</c>, where the Super I/O chips hang off the motherboard — onto the
/// neutral <see cref="MonitorHardware"/>/<see cref="MonitorSensor"/> records.
/// <para>
/// <b>Non-Windows safety (verified empirically on the macOS dev machine):</b> the
/// package only ships implementations under <c>runtimes/win-*</c>, so the LHM assembly
/// cannot load off-Windows — and merely JIT-compiling a method that references LHM
/// types resolves those references and throws <see cref="FileNotFoundException"/>.
/// That includes ANY access to the <c>_computer</c> field — not just type references
/// but also null checks and assignments (the JIT resolves the field's type). The
/// pattern that works: every LHM reference lives in (a) the <c>_computer</c> field
/// declaration (merely loading/constructing the class does not resolve field types)
/// or (b) private <c>*Windows</c> methods that are only ever called after an
/// <see cref="OperatingSystem.IsWindows"/> check (a non-Windows process never
/// JIT-compiles them); all public methods and the state machine are LHM-free — no
/// LHM types, no <c>_computer</c> access — and safe to run on any OS.
/// </para>
/// <para>
/// <b>Graceful degradation (ticket #11):</b> <see cref="Open"/> catches everything —
/// on VMs/non-admin accounts the kernel driver or vendor APIs refuse to load, and the
/// reason is reported via <see cref="UnavailableReason"/> instead of an exception.
/// Per <see cref="Read"/>: a node whose <c>Update()</c> or mapping fails is reported
/// with <see cref="MonitorHardware.UpdateFailed"/> (no sensors) so the collector can
/// log why that hardware contributed nothing; enumeration continues with the remaining
/// nodes and sub-hardware. Out-of-scope LHM categories (network, PSU, battery,
/// controller, power monitor, embedded controller) and sensor types without a
/// counterpart in <see cref="Cpt.Core.Sensors.SensorType"/> are filtered here.
/// </para>
/// <para>
/// <b>Threading:</b> sequential callers only — the host's single sampling loop drives
/// one <see cref="Read"/> at a time (same assumption as the collectors; LHM's own GUI
/// also serializes updates through one background worker).
/// </para>
/// </summary>
public sealed class LhmHardwareMonitor : IHardwareMonitor
{
    private enum MonitorState
    {
        NotOpened,
        Open,
        Failed,
    }

    /// <summary>
    /// LHM's <c>Computer</c> while open. Merely declaring (or constructing) the field
    /// does not resolve its type — but reading/writing it inside a method that gets
    /// JIT-compiled off-Windows does, even for a null check (see class remarks). Only
    /// the Windows-only methods below ever touch it.
    /// </summary>
    private Computer? _computer;

    private MonitorState _state;
    private string? _unavailableReason;

    /// <summary>
    /// The cached ticket #79 device-probe outcome (<c>null</c> = not probed yet). The
    /// process token is fixed per process and the probe must not re-run (ticket #79: no
    /// re-probing) — the first outcome is the outcome.
    /// </summary>
    private Ring0DeviceAccess? _ring0DeviceAccess;

    /// <inheritdoc />
    public bool Open()
    {
        if (_state == MonitorState.Open)
        {
            return true;
        }

        if (_state == MonitorState.Failed)
        {
            // No retry: driver/permission failures are persistent and Computer.Open is
            // expensive (driver load + full hardware enumeration) — see interface remarks.
            return false;
        }

        if (!OperatingSystem.IsWindows())
        {
            Fail("LibreHardwareMonitor can only monitor hardware on Windows.");
            return false;
        }

        return OpenWindows();
    }

    /// <inheritdoc />
    public string? UnavailableReason => _unavailableReason;

    /// <inheritdoc />
    public IReadOnlyList<MonitorHardware> Read()
    {
        // Deliberately NO _computer access in this (or any other non-Windows-JITted)
        // method: even a null check on the field resolves the LHM type at JIT time
        // (verified empirically — see class remarks). The state machine guarantees
        // _computer != null whenever the state is Open; ReadWindows' own try/catch
        // covers any inconsistency defensively.
        if (_state != MonitorState.Open)
        {
            return [];
        }

        return ReadWindows();
    }

    /// <inheritdoc />
    public void Close()
    {
        if (_state != MonitorState.Open)
        {
            return;
        }

        try
        {
            CloseWindows();
        }
        catch (Exception)
        {
            // Best effort: a stubborn close must not crash shutdown; the OS reclaims
            // the handles with the process anyway.
        }

        _state = MonitorState.NotOpened;
        _unavailableReason = null;
    }

    /// <inheritdoc />
    public bool? Ring0DriverInstalled
    {
        get
        {
            // Off-Windows the LHM assembly cannot load (class remarks) — the driver-health
            // signal is not applicable there, and the collector must not warn on a
            // non-Windows host (null = unknown/not-applicable → no warning).
            if (!OperatingSystem.IsWindows())
            {
                return null;
            }

            return Ring0DriverInstalledWindows();
        }
    }

    /// <inheritdoc />
    public Ring0DeviceAccess ProbeRing0DeviceAccess()
    {
        // LHM-free member (ticket #79): Ring0DeviceProbe references no LHM types, so this
        // is JIT-safe on every OS — and the probe self-gates (NotApplicable off-Windows,
        // WindowsBatteryStatusProbe pattern). Cached per instance: the process token is
        // fixed, the first outcome is the outcome (no re-probing — ticket #79).
        if (_ring0DeviceAccess is { } cached)
        {
            return cached;
        }

        var probed = Ring0DeviceProbe.Probe();
        _ring0DeviceAccess = probed;
        return probed;
    }

    // ---- Windows-only paths below: the ONLY members that reference LHM types.
    // They are called exclusively after the OperatingSystem.IsWindows() gate, so a
    // non-Windows process never JIT-compiles them (and never resolves the LHM types).

    // The *Windows methods carry [MethodImpl(NoInlining)] (ticket #11 review n3): the
    // off-Windows JIT guarantee must not rest on inlining heuristics — no *Windows
    // method is ever inlined into a cross-platform-reachable caller, so no LHM type is
    // JIT-resolved off-Windows regardless of future compiler decisions.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool OpenWindows()
    {
        try
        {
            var computer = new Computer
            {
                // Ticket #11 scope: motherboard (temps/fans/voltages — Super I/O chips
                // arrive as sub-hardware), CPU (temps + power via MSR/ECE where the
                // driver allows), GPU (NVIDIA/AMD; Intel iGPUs ride along with the CPU
                // category), memory (DIMM temps) and storage (NVMe/SATA temps). The
                // remaining categories (controller, network, PSU, battery, power
                // monitor) default to false and stay out.
                IsMotherboardEnabled = true,
                IsCpuEnabled = true,
                IsGpuEnabled = true,
                IsMemoryEnabled = true,
                IsStorageEnabled = true,
            };
            computer.Open();

            _computer = computer;
            _state = MonitorState.Open;
            _unavailableReason = null;
            return true;
        }
        catch (Exception ex)
        {
            // Graceful degradation: on a VM or a non-admin account the kernel driver /
            // vendor APIs may refuse to load. Report the reason; never throw.
            Fail($"{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool? Ring0DriverInstalledWindows()
    {
        try
        {
            // LHM's registry-based install check (the PawnIO uninstall entry's
            // DisplayVersion; cached in PawnIo's static constructor — verified against
            // the bundled 0.9.6 package). The registry read can throw (and a throwing
            // static constructor poisons the type for the whole process), so the seam
            // contract's never-throws rule degrades every failure to unknown (null).
            return PawnIo.IsInstalled;
        }
        catch (Exception)
        {
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private IReadOnlyList<MonitorHardware> ReadWindows()
    {
        var hardware = new List<MonitorHardware>();
        try
        {
            foreach (var node in _computer!.Hardware)
            {
                VisitWindows(node, hardware);
            }
        }
        catch (Exception)
        {
            // Contract: never throws. A broken tree degrades to whatever was collected.
        }

        return hardware;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void VisitWindows(IHardware node, List<MonitorHardware> sink)
    {
        try
        {
            // LHM does not self-update: refresh this node's sensors before reading them
            // (the LHM GUI drives Update() the same way, via its update visitor).
            node.Update();
            if (TryMapHardware(node, out var mapped))
            {
                sink.Add(mapped);
            }
        }
        catch (Exception)
        {
            // Update or mapping failed (broken driver/permissions): report the node
            // without sensors so the collector can log why it contributed nothing.
            if (TryMapHardwareKind(node.HardwareType, out var kind))
            {
                sink.Add(new MonitorHardware(kind, SafeText(node.Identifier.ToString()), SafeText(node.Name), [], UpdateFailed: true));
            }
        }

        try
        {
            // Sub-hardware carries the Super I/O chips (and the embedded controller,
            // which the kind filter drops) — recurse so board sensors are not missed.
            foreach (var sub in node.SubHardware)
            {
                VisitWindows(sub, sink);
            }
        }
        catch (Exception)
        {
            // Sub-tree unreadable: skip it; the node itself is already reported.
        }
    }

    private static bool TryMapHardware(IHardware node, out MonitorHardware mapped)
    {
        if (!TryMapHardwareKind(node.HardwareType, out var kind))
        {
            mapped = null!;
            return false;
        }

        var sensors = new List<MonitorSensor>();
        foreach (var sensor in node.Sensors)
        {
            if (TryMapSensor(sensor, out var monitorSensor))
            {
                sensors.Add(monitorSensor);
            }
        }

        mapped = new MonitorHardware(kind, SafeText(node.Identifier.ToString()), SafeText(node.Name), sensors);
        return true;
    }

    /// <summary>
    /// LHM <c>HardwareType</c> → <see cref="MonitorHardwareKind"/>; categories outside
    /// the ticket #11 scope (network, cooler, embedded controller, PSU, battery, power
    /// monitor) map to <c>false</c> and are dropped.
    /// </summary>
    private static bool TryMapHardwareKind(HardwareType hardwareType, out MonitorHardwareKind kind)
    {
        switch (hardwareType)
        {
            case HardwareType.Cpu:
                kind = MonitorHardwareKind.Cpu;
                return true;
            case HardwareType.GpuNvidia:
            case HardwareType.GpuAmd:
            case HardwareType.GpuIntel:
                kind = MonitorHardwareKind.Gpu;
                return true;
            case HardwareType.Motherboard:
                kind = MonitorHardwareKind.Motherboard;
                return true;
            case HardwareType.SuperIO:
                kind = MonitorHardwareKind.SuperIO;
                return true;
            case HardwareType.Memory:
                kind = MonitorHardwareKind.Memory;
                return true;
            case HardwareType.Storage:
                kind = MonitorHardwareKind.Storage;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    /// <summary>
    /// LHM <c>SensorType</c> → <see cref="MonitorSensorKind"/>; the types without a
    /// counterpart in <see cref="Cpt.Core.Sensors.SensorType"/> (clock, load, control,
    /// …) map to <c>false</c> and are dropped. Values pass through as-is (including
    /// NaN/infinity) — validation is the collector's job so it can log the reason.
    /// </summary>
    private static bool TryMapSensor(ISensor sensor, out MonitorSensor mapped)
    {
        MonitorSensorKind kind;
        switch (sensor.SensorType)
        {
            case SensorType.Temperature:
                kind = MonitorSensorKind.Temperature;
                break;
            case SensorType.Power:
                kind = MonitorSensorKind.Power;
                break;
            case SensorType.Fan:
                kind = MonitorSensorKind.Fan;
                break;
            case SensorType.Voltage:
                kind = MonitorSensorKind.Voltage;
                break;
            default:
                mapped = null!;
                return false;
        }

        mapped = new MonitorSensor(
            kind,
            SafeText(sensor.Identifier.ToString()),
            SafeText(sensor.Name),
            sensor.Value is float value ? value : null);
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CloseWindows()
    {
        // The field clear lives HERE (not in Close()) because Close() is JIT-compiled
        // on every OS and must not touch _computer (class remarks). try/finally: a
        // stubborn LHM close must not leave the field pointing at a dead computer.
        try
        {
            _computer?.Close();
        }
        finally
        {
            _computer = null;
        }
    }

    /// <summary>Defensive text coercion for identifiers/names (never null/empty crashes).</summary>
    private static string SafeText(string? text) => string.IsNullOrWhiteSpace(text) ? string.Empty : text.Trim();

    private void Fail(string reason)
    {
        _state = MonitorState.Failed;
        _unavailableReason = reason;
    }
}
