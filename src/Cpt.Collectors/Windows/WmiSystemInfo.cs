using System.Management;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;

namespace Cpt.Collectors.Windows;

/// <summary>
/// Production <see cref="IWmiSystemInfo"/> on top of <c>System.Management</c>
/// (ticket #36): reads the basic identity (CPU model, OS name) that the WMI fallback
/// logs when the LibreHardwareMonitor driver stack cannot load at all.
/// <para>
/// <b>Non-Windows safety (the <see cref="LhmHardwareMonitor"/> pattern, ticket #11):</b>
/// the System.Management package ships a managed assembly for every TFM — it LOADS on
/// every platform — but its WMI implementation is Windows-only: a query off-Windows
/// throws <see cref="PlatformNotSupportedException"/> (verified empirically on the
/// macOS dev host: assembly loads, types resolve, the query throws). All
/// <c>System.Management</c> references therefore live in private <c>*Windows</c>
/// methods that are only ever called after an <see cref="OperatingSystem.IsWindows"/>
/// check (a non-Windows process never JIT-compiles them — and never attempts the
/// Windows-only API at all), and carry <c>[MethodImpl(NoInlining)]</c> so the pattern
/// does not rest on inlining heuristics. The class has no fields and no
/// <c>System.Management</c> types in any signature — constructing it and calling
/// <see cref="Read"/> is safe on every OS (the gate short-circuits to <c>null</c>).
/// </para>
/// <para>
/// <b>Graceful degradation (ticket #36):</b> <see cref="Read"/> catches everything —
/// a WMI failure (service down, permissions, …) degrades to <c>null</c> (the
/// seam's never-throw contract), never an exception and never a fabricated value.
/// </para>
/// <para>
/// <b>Threading:</b> sequential callers only — the host's single sampling loop drives
/// one read at a time (same assumption as the collectors).
/// </para>
/// </summary>
public sealed class WmiSystemInfo : IWmiSystemInfo
{
    /// <inheritdoc />
    public WmiSystemInfoSnapshot? Read()
    {
        if (!OperatingSystem.IsWindows())
        {
            // WMI is Windows-only (off-Windows a query would throw
            // PlatformNotSupportedException): the gate keeps the non-Windows host from
            // ever attempting it — the fallback simply has nothing to say there.
            return null;
        }

        return ReadWindows();
    }

    // ---- Windows-only paths below: the ONLY members that reference System.Management
    // types. They are called exclusively after the OperatingSystem.IsWindows() gate, so
    // a non-Windows process never JIT-compiles them — and never attempts the Windows-only
    // WMI API (which would throw PlatformNotSupportedException off-Windows; class remarks).
    // Like the LHM monitor's *Windows methods they carry [MethodImpl(NoInlining)] so the
    // pattern does not rest on inlining heuristics — plus [SupportedOSPlatform]
    // (System.Management's own platform annotation), which keeps the CA1416 platform
    // analysis honest about where these methods are allowed to run.

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SupportedOSPlatform("windows")]
    private static WmiSystemInfoSnapshot? ReadWindows()
    {
        try
        {
            // Basic identity only (ticket #36 scope: "OS/CPU identity"): Win32_Processor's
            // Name is the CPU model, Win32_OperatingSystem.Caption the OS name. Multi-socket
            // machines: the first row reporting a non-empty name wins (WMI enumeration order
            // is stable in practice, and this is identity context for a log line — never key
            // material, so the SensorKeys stable-ordering rules do not apply here).
            var cpuModel = QueryFirstPropertyValue("Win32_Processor", "Name");
            var osName = QueryFirstPropertyValue("Win32_OperatingSystem", "Caption");
            return new WmiSystemInfoSnapshot(cpuModel, osName);
        }
        catch (Exception)
        {
            // Seam contract: never throws. A WMI failure degrades to null — the
            // collector then stays silent about the fallback (no fabricated values).
            return null;
        }
    }

    /// <summary>
    /// The first row's value of one string property of a WMI class, trimmed; <c>null</c>
    /// when no row reports a non-empty value. The WQL names are code-owned constants
    /// (never user input), so the interpolation is injection-free.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    [SupportedOSPlatform("windows")]
    private static string? QueryFirstPropertyValue(string wmiClass, string property)
    {
        using var searcher = new ManagementObjectSearcher($"SELECT {property} FROM {wmiClass}");
        foreach (var item in searcher.Get())
        {
            // Enumerated as object + pattern-matched: ManagementObjectCollection's
            // enumeration shape must not depend on the package's interface details.
            if (item is ManagementBaseObject row && row[property] is string value && !string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }
}
