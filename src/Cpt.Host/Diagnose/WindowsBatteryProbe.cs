using System.Runtime.InteropServices;

namespace Cpt.Host.Diagnose;

/// <summary>
/// Battery presence section for the Windows diagnose report (ticket #46 — informational):
/// maps an <see cref="IBatteryStatusProbe"/> result into the report model. The product does
/// not collect battery sensors — the WMI-based fallback for when the LHM driver cannot load
/// (ticket #36) provides basic system info (CPU model, OS name), not battery data; the report
/// says so instead of pretending the gap is a defect.
/// </summary>
public sealed class WindowsBatteryProbe : IDiagnoseProbe
{
    private readonly IBatteryStatusProbe _battery;

    /// <param name="battery">Battery probe seam (tests inject a fake; production is <see cref="WindowsBatteryStatusProbe"/>).</param>
    public WindowsBatteryProbe(IBatteryStatusProbe battery)
    {
        ArgumentNullException.ThrowIfNull(battery);
        _battery = battery;
    }

    /// <inheritdoc />
    public string SectionTitle => "Battery (informational)";

    /// <inheritdoc />
    public Task<DiagnoseSection> ProbeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var status = _battery.Probe();
        DiagnoseSource source = status.Outcome switch
        {
            BatteryProbeOutcome.Present => new DiagnoseSource(
                "battery",
                DiagnoseSourceStatus.PresentNotCollected,
                $"{Describe(status.Detail)} not collected (informational only — the WMI system-info fallback (#36) covers CPU/OS identity, not batteries).",
                []),
            BatteryProbeOutcome.Absent => new DiagnoseSource(
                "battery",
                DiagnoseSourceStatus.Absent,
                "no system battery detected (desktop/server).",
                []),
            BatteryProbeOutcome.Unknown => new DiagnoseSource(
                "battery",
                DiagnoseSourceStatus.Unavailable,
                Describe(status.Detail),
                []),
            _ => new DiagnoseSource( // Unavailable (and any future outcome): degrade, never throw
                "battery",
                DiagnoseSourceStatus.Unavailable,
                Describe(status.Detail),
                []),
        };

        var verdict = status.Outcome switch
        {
            BatteryProbeOutcome.Present => "A system battery is present — informational only (the product does not collect battery sensors).",
            BatteryProbeOutcome.Absent => "No system battery — nothing to report (informational).",
            _ => $"Battery presence could not be determined: {Describe(status.Detail)}",
        };

        return Task.FromResult(new DiagnoseSection(SectionTitle, verdict, [source]));
    }

    private static string Describe(string? detail) =>
        string.IsNullOrWhiteSpace(detail) ? "no further details" : detail;
}

/// <summary>
/// Production <see cref="IBatteryStatusProbe"/> on top of <c>kernel32</c>'s
/// <c>GetSystemPowerStatus</c> (ticket #46): the classic zero-dependency Windows battery
/// presence check. <b>Non-Windows safety:</b> the API is invoked only behind an
/// <see cref="OperatingSystem.IsWindows"/> gate, and every failure degrades to a result —
/// the method never throws (same defensive contract as <c>LhmHardwareMonitor</c>).
/// <para>
/// The flag mapping is a pure static function (<see cref="MapStatus"/>) so the decision
/// logic is unit-testable on every OS without the API.
/// </para>
/// </summary>
public sealed class WindowsBatteryStatusProbe : IBatteryStatusProbe
{
    // winbase.h flag values (BATTERY_FLAGS).
    private const uint BatteryFlagCharging = 0x08;
    private const uint BatteryFlagNoBattery = 0x80;
    private const uint BatteryFlagUnknown = 0xFF;
    private const uint BatteryPercentUnknown = 0xFF;

    /// <inheritdoc />
    public BatteryStatus Probe()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new BatteryStatus(BatteryProbeOutcome.Unavailable, "the battery probe is Windows-only.");
        }

        try
        {
            if (!GetSystemPowerStatus(out var status))
            {
                var error = Marshal.GetLastWin32Error();
                return new BatteryStatus(BatteryProbeOutcome.Unknown, $"GetSystemPowerStatus failed (Win32 error {error.ToString(System.Globalization.CultureInfo.InvariantCulture)}).");
            }

            return MapStatus(status.AcLineStatus, status.BatteryFlag, status.BatteryLifePercent);
        }
        catch (Exception ex)
        {
            // DllNotFoundException / EntryPointNotFoundException and friends: the probe is
            // informational — degrade, never throw into the report.
            return new BatteryStatus(BatteryProbeOutcome.Unavailable, $"the power-status API is unavailable ({ex.GetType().Name}).");
        }
    }

    /// <summary>
    /// Maps the raw <c>SYSTEM_POWER_STATUS</c> fields onto the probe result (pure — unit-
    /// testable on every OS). Flag precedence: UNKNOWN (0xFF) first — its bits would
    /// otherwise satisfy the NO_BATTERY test — then NO_BATTERY (a desktop reports it);
    /// otherwise the battery is present and the detail combines charge state, percentage
    /// and line power.
    /// </summary>
    internal static BatteryStatus MapStatus(uint acLineStatus, uint batteryFlag, uint batteryPercent)
    {
        if (batteryFlag == BatteryFlagUnknown)
        {
            return new BatteryStatus(BatteryProbeOutcome.Unknown, "the battery status is reported as unknown.");
        }

        if ((batteryFlag & BatteryFlagNoBattery) != 0)
        {
            return new BatteryStatus(BatteryProbeOutcome.Absent, null);
        }

        var parts = new List<string>();
        if ((batteryFlag & BatteryFlagCharging) != 0)
        {
            parts.Add("charging");
        }

        if (batteryPercent <= 100)
        {
            parts.Add($"{batteryPercent.ToString(System.Globalization.CultureInfo.InvariantCulture)}% charge");
        }
        else if (batteryPercent == BatteryPercentUnknown)
        {
            parts.Add("charge unknown");
        }

        switch (acLineStatus)
        {
            case 1:
                parts.Add("on AC power");
                break;
            case 0:
                parts.Add("on battery");
                break;
            case 255:
                parts.Add("line power status unknown");
                break;
        }

        return new BatteryStatus(BatteryProbeOutcome.Present, parts.Count > 0 ? string.Join(", ", parts) : null);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out NativeSystemPowerStatus status);

    /// <summary>
    /// <c>SYSTEM_POWER_STATUS</c> (winbase.h): six DWORDs in declaration order. Only the
    /// first three are consumed by the diagnose probe; the rest are declared for layout
    /// correctness.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativeSystemPowerStatus
    {
        public readonly uint AcLineStatus;        // 0 = offline, 1 = online, 255 = unknown
        public readonly uint BatteryFlag;         // BATTERY_FLAGS (see the constants above)
        public readonly uint BatteryLifePercent;  // 0–100, or 255 when unknown
        public readonly uint SystemStatusFlag;
        public readonly int BatteryLifeTime;      // seconds, -1 when unknown
        public readonly int BatteryFullLifeTime;  // seconds, -1 when unknown
    }
}
