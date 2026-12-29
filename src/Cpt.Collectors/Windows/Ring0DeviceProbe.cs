using System.Runtime.InteropServices;

namespace Cpt.Collectors.Windows;

/// <summary>
/// CPT-side probe for the PawnIO ring0 device (ticket #79): attempts the SAME device open
/// the bundled LibreHardwareMonitor 0.9.6 performs for CPU-side sensor reads, and classifies
/// the outcome — the device-level complement to the registry-only install check
/// (<see cref="IHardwareMonitor.Ring0DriverInstalled"/>, LHM's <c>PawnIo.IsInstalled</c>).
/// The registry says whether a driver is INSTALLED; the #53 machine session proved an
/// installed, loaded driver can still DENY this process's device open (the non-elevated
/// token) while LHM zero-fills those reads silently. The probe mirrors LHM's open exactly,
/// so its classification cannot diverge from what LHM's own open would find for this
/// process's token.
/// <para>
/// <b>Non-Windows safety:</b> the P/Invoke runs only behind an
/// <see cref="OperatingSystem.IsWindows"/> gate (the <c>WindowsBatteryStatusProbe</c>
/// pattern — the declarations reference no platform-specific types, so merely JITting this
/// class is safe on every OS); off-Windows the probe reports
/// <see cref="Ring0DeviceAccess.NotApplicable"/> — zero behavior change on the
/// Linux/macOS paths. <b>Contract:</b> never throws — every indeterminate outcome (any
/// other Win32 error, an unavailable API) degrades to
/// <see cref="Ring0DeviceAccess.Unknown"/>; the collector must never warn on ambiguity
/// (fail-open).
/// </para>
/// </summary>
internal static class Ring0DeviceProbe
{
    /// <summary>
    /// The PawnIO device path — <b>version-pinned to the bundled LibreHardwareMonitor
    /// 0.9.6</b> (verified from the shipped DLL in the #53 machine session, 2026-12-29,
    /// and against the 0.9.6 source: the open is inlined in <c>PawnIo.LoadModuleFromResource</c>
    /// there — master later extracted it as <c>PawnIo.OpenDevice</c> with identical
    /// parameters). LHM changed this path once before: PawnIO 2.1.0 moved the device
    /// (LibreHardwareMonitor#2220; PawnIO 2.2.0 brought the old path back as a symlink).
    /// ON A LIBRARY VERSION BUMP, REVISIT THIS CONSTANT — and note that newer LHM versions
    /// expose a native <c>PawnIo.CanOpenDevice()</c> ("checks whether the current process
    /// can open the PawnIO device"), ABSENT in the bundled 0.9.6: that is why CPT probes
    /// the device itself instead of asking the library.
    /// </summary>
    private const string DevicePath = @"\\?\GLOBALROOT\Device\PawnIO";

    // CreateFileW arguments and Win32 error codes (winbase.h / winerror.h), mirrored from
    // LHM 0.9.6's open: FILE_SHARE_READ | FILE_SHARE_WRITE, OPEN_EXISTING,
    // FILE_ATTRIBUTE_NORMAL; the classified errors are ERROR_FILE_NOT_FOUND and
    // ERROR_ACCESS_DENIED.
    private const uint ShareModeRead = 0x00000001;
    private const uint ShareModeWrite = 0x00000002;
    private const uint CreationOpenExisting = 0x00000003;
    private const uint FlagsAttributeNormal = 0x00000080;
    private const int Win32FileNotFound = 2;
    private const int Win32AccessDenied = 5;

    /// <summary>
    /// <see cref="CreateFileW"/>'s INVALID_HANDLE_VALUE. (A failure returns this, not
    /// <see cref="IntPtr.Zero"/>.)
    /// </summary>
    private static readonly IntPtr InvalidHandleValue = new(-1);

    /// <summary>
    /// The dwDesiredAccess LHM 0.9.6 passes: it casts <see cref="FileAccess.ReadWrite"/> to
    /// <see cref="uint"/> — the value is 3 (Read=1 | Write=2), NOT GENERIC_READ |
    /// GENERIC_WRITE (0xC0000000). Mirrored LITERALLY on purpose: the probe must replicate
    /// LHM's exact call so its classification cannot diverge from what LHM's own open would
    /// find (the device's security descriptor is what filters the token — machine-proven in
    /// the #53 session — but a probe requesting different access bits could legitimately be
    /// treated differently).
    /// </summary>
    private const uint DesiredAccess = (uint)FileAccess.ReadWrite;

    /// <summary>
    /// Probes the device once and classifies the outcome; never throws (the contract above).
    /// The caller caches the outcome (the process token is fixed — no re-probing, ticket
    /// #79); the probe itself does not memoize.
    /// </summary>
    public static Ring0DeviceAccess Probe()
    {
        if (!OperatingSystem.IsWindows())
        {
            return Ring0DeviceAccess.NotApplicable;
        }

        try
        {
            var handle = CreateFileW(
                DevicePath,
                DesiredAccess,
                ShareModeRead | ShareModeWrite,
                IntPtr.Zero,
                CreationOpenExisting,
                FlagsAttributeNormal,
                IntPtr.Zero);

            if (handle == InvalidHandleValue)
            {
                var error = Marshal.GetLastWin32Error();
                return error switch
                {
                    Win32AccessDenied => Ring0DeviceAccess.Denied,
                    Win32FileNotFound => Ring0DeviceAccess.Absent,
                    _ => Ring0DeviceAccess.Unknown, // fail-open: never warn on ambiguity
                };
            }

            // Opened — the classification is complete; release the handle immediately (the
            // probe reads nothing). A failed close is irrelevant to the outcome: the open
            // already proved accessibility, and the OS reclaims the handle with the process.
            CloseHandle(handle);
            return Ring0DeviceAccess.Accessible;
        }
        catch (Exception)
        {
            // DllNotFoundException / EntryPointNotFoundException and friends: indeterminate
            // — fail-open (never warn on ambiguity).
            return Ring0DeviceAccess.Unknown;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
