namespace Cpt.Collectors.Windows;

/// <summary>
/// Seam to Windows Management Instrumentation for <b>basic system info</b> (ticket #36):
/// the WMI-backed fallback that answers "what machine is this?" when the
/// LibreHardwareMonitor driver stack cannot load at all (VMs, locked-down systems,
/// Secure Boot restrictions — the <see cref="IHardwareMonitor.Open"/> failure case
/// that <c>LhmCollector</c> reports as <c>lhm:unavailable</c>). Without it those
/// machines hand the operator nothing; with it they get the basic identity instead.
/// <para>
/// <b>Scope boundaries (ticket #36 + the #53 scope note):</b> identity ONLY — this
/// seam never produces sensor values. WMI has no CPU power source, and the product
/// is power-only telemetry (#45), so there is no honest telemetry to fall back to;
/// identity is not a sensor value either. The fallback publishes no sensors and thus
/// cannot collide with the LHM collector's key space, and it must not fabricate
/// values to fill the gap. Its trigger is the <see cref="IHardwareMonitor.Open"/>
/// failure ONLY — the "opens fine, reads 0" failure mode (absent PawnIO driver,
/// #53) is the driver-health warning's territory, not this seam's.
/// </para>
/// <para>
/// <b>Contract:</b> same never-throw philosophy as <see cref="IHardwareMonitor"/> —
/// <see cref="Read"/> never throws; a WMI failure (service down, permissions, a
/// non-Windows host) degrades to <c>null</c> / empty fields, never an exception and
/// never a made-up value. The production implementation (<see cref="WmiSystemInfo"/>)
/// touches <c>System.Management</c> types only behind an
/// <see cref="OperatingSystem.IsWindows"/> gate + <c>[MethodImpl(NoInlining)]</c>
/// methods: the package's managed assembly loads on every platform, but its WMI
/// implementation is Windows-only (a query off-Windows throws
/// <see cref="PlatformNotSupportedException"/> — verified empirically), so the gate
/// keeps non-Windows hosts from ever attempting it (the LhmHardwareMonitor pattern,
/// ticket #11).
/// </para>
/// <para>
/// <b>Threading:</b> sequential callers — like the collector that consumes it, the
/// host's single sampling loop drives one read at a time.
/// </para>
/// </summary>
public interface IWmiSystemInfo
{
    /// <summary>
    /// Reads the basic system info snapshot (CPU model, OS name). Never throws.
    /// <c>null</c> when the info could not be read at all (WMI unavailable, failure,
    /// or a non-Windows host) — the consumer degrades silently then. A non-null
    /// snapshot's fields are <c>null</c> when that one piece was not reported
    /// (partial identity is still worth reporting); they are never empty/whitespace
    /// in a non-null field (a source that reports nothing usable reports <c>null</c>).
    /// </summary>
    WmiSystemInfoSnapshot? Read();
}

/// <summary>
/// One basic-system-info reading as reported by an <see cref="IWmiSystemInfo"/>:
/// the machine's identity, nothing more. Every field is <c>null</c> when that piece
/// was not reported — a field is never fabricated (the never-fabricate invariant
/// applies to identity too).
/// </summary>
/// <param name="CpuModel">
/// The CPU model as reported by WMI (e.g. <c>AMD Ryzen 7 5800X</c> —
/// <c>Win32_Processor</c>'s <c>Name</c>), or <c>null</c> when not reported.
/// On a multi-socket machine this is the first CPU WMI enumerates — identity
/// context for a log line, never key material, so enumeration order is harmless.
/// </param>
/// <param name="OsName">
/// The operating system name as reported by WMI (e.g.
/// <c>Microsoft Windows 11 Pro</c> — <c>Win32_OperatingSystem</c>'s <c>Caption</c>),
/// or <c>null</c> when not reported.
/// </param>
public sealed record WmiSystemInfoSnapshot(string? CpuModel, string? OsName);
