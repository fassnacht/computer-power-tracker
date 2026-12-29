namespace Cpt.Collectors.Windows;

/// <summary>
/// Seam to the Windows hardware monitoring stack (ticket #11): a thin, never-throwing
/// abstraction over LibreHardwareMonitorLib's <c>Computer</c>, so that every mapping,
/// registration and degradation decision in <see cref="LhmCollector"/> is unit-testable
/// with fakes on any OS — the same philosophy as the Linux collectors'
/// <c>SysFsReader</c>/<c>IProcessRunner</c> seams (ticket #3).
/// <para>
/// The production implementation (<see cref="LhmHardwareMonitor"/>) constructs LHM types
/// only behind an <see cref="OperatingSystem.IsWindows"/> gate: the NuGet package ships
/// reference assemblies for all platforms but implementations only under
/// <c>runtimes/win-*</c>, so the LHM assembly cannot even load off-Windows.
/// </para>
/// <para>
/// <b>Contract:</b> no method ever throws — a monitoring failure degrades to
/// <c>false</c>/<see cref="UnavailableReason"/>/an empty read, never an exception
/// (the sampling loop must not see collector-internal failures as crashes).
/// <see cref="Open"/> is idempotent: repeated calls return the cached outcome without
/// re-opening (a failed open is not retried — driver/permission failures are persistent
/// and <c>Computer.Open</c> is expensive). <see cref="Close"/> releases the hardware
/// handles, is idempotent, and resets the monitor so a later <see cref="Open"/> can
/// try again.
/// </para>
/// <para>
/// <b>Threading:</b> like the collectors that consume it, the monitor assumes sequential
/// callers — the host's single sampling loop drives one read at a time.
/// </para>
/// </summary>
public interface IHardwareMonitor
{
    /// <summary>
    /// Opens the hardware monitoring API (idempotent — see the interface remarks).
    /// Returns <c>true</c> when hardware is available for reading; <c>false</c> when it
    /// is not (no Windows, driver/permission failure) — in the latter case
    /// <see cref="UnavailableReason"/> explains why. Never throws.
    /// </summary>
    bool Open();

    /// <summary>
    /// Why the last <see cref="Open"/> attempt failed (human-readable, safe to log);
    /// <c>null</c> when the monitor is open or has not been attempted yet.
    /// </summary>
    string? UnavailableReason { get; }

    /// <summary>
    /// Reads one snapshot of all currently known hardware and their sensors. Returns an
    /// empty list when the monitor is not open or nothing is exposed; never throws.
    /// Values that the hardware/driver did not report arrive as <c>null</c>
    /// (<see cref="MonitorSensor.Value"/>) — that is a normal degradation, not an error
    /// of this method.
    /// </summary>
    IReadOnlyList<MonitorHardware> Read();

    /// <summary>
    /// Releases the hardware handles (idempotent). After closing, <see cref="Read"/>
    /// returns empty and <see cref="Open"/> may be attempted again. Never throws.
    /// </summary>
    void Close();

    /// <summary>
    /// Whether the PawnIO ring0 driver is installed (ticket #53): LibreHardwareMonitor
    /// ≥ 0.9.5 reads CPU-side sensors (AMD Zen MSR/SMN, Intel MSR — power and more)
    /// through this kernel driver, and zero-fills the reads when it is absent — CPU
    /// power would then be published as a fabricated 0. <c>true</c> = installed,
    /// <c>false</c> = definitively absent, <c>null</c> = unknown or not applicable
    /// (off-Windows, or the detection failed) — consumers must treat only
    /// <c>false</c> as actionable and never warn on <c>null</c>. The signal is only
    /// as good as the underlying check (LHM reads the PawnIO uninstall registry
    /// entry): "installed" does not guarantee the driver loads (Secure Boot/HVCI can
    /// block it) — and that case must never cause sensor suppression. Follows the
    /// interface contract: never throws; a failing detection degrades to <c>null</c>.
    /// </summary>
    bool? Ring0DriverInstalled { get; }
}

/// <summary>
/// The hardware instance categories relevant to ticket #11 — a deliberately smaller
/// subset of LibreHardwareMonitor's <c>HardwareType</c> (network, PSU, battery,
/// controller, power-monitor and embedded-controller devices are out of the ticket's
/// scope and are filtered by the production monitor).
/// </summary>
public enum MonitorHardwareKind
{
    /// <summary>A CPU package (socket).</summary>
    Cpu,

    /// <summary>A discrete/integrated GPU (NVIDIA, AMD or Intel).</summary>
    Gpu,

    /// <summary>The mainboard itself (ACPI/SMBIOS-level sensors).</summary>
    Motherboard,

    /// <summary>
    /// A Super I/O chip (Nuvoton/Nuviton/IT87/… family) hanging off the motherboard —
    /// the classic source of board temperatures, fans and voltages.
    /// </summary>
    SuperIO,

    /// <summary>A memory module (DIMM temperature where exposed).</summary>
    Memory,

    /// <summary>A storage device (NVMe/SATA temperature where SMART is accessible).</summary>
    Storage,
}

/// <summary>
/// The physical quantities collected by ticket #11 — the subset of LibreHardwareMonitor's
/// <c>SensorType</c> that maps onto <see cref="Cpt.Core.Sensors.SensorType"/> (clock,
/// load, control and the remaining LHM types have no counterpart and are filtered).
/// </summary>
public enum MonitorSensorKind
{
    /// <summary>Temperature in degrees Celsius.</summary>
    Temperature,

    /// <summary>Electrical power in watts.</summary>
    Power,

    /// <summary>Fan speed in RPM.</summary>
    Fan,

    /// <summary>Voltage in volts.</summary>
    Voltage,
}

/// <summary>
/// One hardware instance as reported by an <see cref="IHardwareMonitor"/>: a stable
/// identity plus the sensors it currently exposes.
/// </summary>
/// <param name="Kind">The hardware category (drives the component-group mapping).</param>
/// <param name="Identifier">
/// Stable hardware identity string (LHM: e.g. <c>/intelcpu/0</c>, <c>/gpu-nvidia/1</c>,
/// <c>/lpc/nct6779d/0</c>, <c>/motherboard</c>). Collectors sort instances by this
/// identifier so instance indices derive from hardware topology, never from enumeration
/// side effects (SensorKeys scheme).
/// </param>
/// <param name="Name">Human-readable device name (display only — never part of a key).</param>
/// <param name="Sensors">
/// The sensors the hardware exposes this cycle, in the monitor's enumeration order.
/// A sensor with a <c>null</c> value (read failure, e.g. MSR/ECE power without admin
/// rights) is still listed — its presence keeps the hardware's group membership (and
/// thus the instance indices) stable across cycles. Known limit (ticket #11 review m2):
/// a sensor LHM <i>deactivates</i> on read failure vanishes from the list entirely
/// (e.g. Intel core VID without admin rights) and cannot be kept listed this way — a
/// node whose sensors are all deactivated drops out of its group for that cycle.
/// </param>
/// <param name="UpdateFailed">
/// <c>true</c> when the hardware could not be refreshed this cycle (driver failure):
/// <paramref name="Sensors"/> is then empty and the node contributes no readings.
/// </param>
public sealed record MonitorHardware(
    MonitorHardwareKind Kind,
    string Identifier,
    string Name,
    IReadOnlyList<MonitorSensor> Sensors,
    bool UpdateFailed = false);

/// <summary>
/// One sensor reading as reported by an <see cref="IHardwareMonitor"/>.
/// </summary>
/// <param name="Kind">The physical quantity (maps 1:1 onto <see cref="Cpt.Core.Sensors.SensorType"/>).</param>
/// <param name="Identifier">
/// Stable sensor identity string (LHM: <c>&lt;hardware identifier&gt;/&lt;sensor type&gt;/&lt;index&gt;</c>,
/// e.g. <c>/gpu-nvidia/0/temperature/7</c>). Used for log messages and deterministic
/// ordering — never part of a sensor key (keys carry the sanitized display name).
/// </param>
/// <param name="Name">Human-readable sensor name (e.g. "GPU Hot Spot"); feeds the display name.</param>
/// <param name="Value">
/// The last reading, or <c>null</c> when the hardware/driver reported none this cycle
/// (a normal degradation — e.g. NVMe SMART or CPU power requiring admin access).
/// </param>
public sealed record MonitorSensor(MonitorSensorKind Kind, string Identifier, string Name, double? Value);
