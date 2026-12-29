using Cpt.Collectors.Windows;

namespace Cpt.Tests.Collectors.Windows;

/// <summary>
/// Shared test doubles for the Windows collector tests (ticket #11): a programmable
/// <see cref="IHardwareMonitor"/> plus shorthand builders for fake hardware snapshots.
/// The fake implements the seam contract (never throws) — no mocking frameworks, same
/// approach as the Linux/sampling doubles. The capturing logger is reused from the
/// Linux test doubles (same assembly). Unit tests never touch real hardware: the
/// production <see cref="LhmHardwareMonitor"/> is exercised only by its own contract
/// tests (see <see cref="LhmHardwareMonitorTests"/>). Ticket #36 adds the
/// <see cref="FakeWmiSystemInfo"/> double for the WMI fallback — likewise no real WMI
/// is touched on any OS (the acceptance criterion: the fallback is testable via the
/// seam on CI).
/// </summary>

/// <summary>
/// Programmable <see cref="IHardwareMonitor"/>: the open outcome, the unavailable
/// reason and the hardware snapshot are injected; the call counts let tests assert the
/// degradation policy (no reads while unopened, one close per dispose, …). Repeated
/// <see cref="Open"/> calls behave like the real seam: the outcome is stable, the
/// hardware open itself is not retried.
/// </summary>
internal sealed class FakeHardwareMonitor : IHardwareMonitor
{
    private readonly bool _openSucceeds;
    private readonly string? _unavailableReason;
    private bool _open;

    /// <param name="openSucceeds">Whether <see cref="Open"/> succeeds (false = the VM/non-admin case).</param>
    /// <param name="unavailableReason">Reason reported when the open fails.</param>
    /// <param name="hardware">The snapshot <see cref="Read"/> returns while open.</param>
    /// <param name="ring0DriverInstalled">The injected PawnIO driver-health signal (ticket #53); default <c>null</c> = unknown/not-applicable, so tests that do not care are unaffected.</param>
    /// <param name="zeroFillReads">The injected zero-filled-read failure mode (tickets #53/#78); default <c>false</c>, so tests that do not care are unaffected. See <see cref="ZeroFillReads"/>.</param>
    /// <param name="ring0DeviceAccess">The injected device-probe outcome (ticket #79); default <see cref="Ring0DeviceAccess.Unknown"/> = indeterminate (fail-open), so tests that do not care never see a probe warning.</param>
    public FakeHardwareMonitor(
        bool openSucceeds = true,
        string? unavailableReason = null,
        IReadOnlyList<MonitorHardware>? hardware = null,
        bool? ring0DriverInstalled = null,
        bool zeroFillReads = false,
        Ring0DeviceAccess ring0DeviceAccess = Ring0DeviceAccess.Unknown)
    {
        _openSucceeds = openSucceeds;
        _unavailableReason = unavailableReason;
        Hardware = hardware ?? [];
        Ring0DriverInstalled = ring0DriverInstalled;
        ZeroFillReads = zeroFillReads;
        DeviceAccess = ring0DeviceAccess;
    }

    /// <summary>The snapshot <see cref="Read"/> returns while open — tests swap it between cycles.</summary>
    public IReadOnlyList<MonitorHardware> Hardware { get; set; }

    /// <summary>
    /// The injected PawnIO driver-health signal (ticket #53): <c>false</c> = definitively
    /// absent (the collector warns once per process), <c>true</c> = installed, <c>null</c> =
    /// unknown/not-applicable (no warning). Tests flip it between cycles.
    /// </summary>
    public bool? Ring0DriverInstalled { get; set; }

    /// <summary>
    /// The injected zero-filled-read failure mode (tickets #53/#78): when <c>true</c>,
    /// <see cref="Read"/> returns the snapshot with EVERY power reading replaced by a
    /// fabricated 0.0 — the shape LibreHardwareMonitor produces when the PawnIO ring0
    /// driver is absent or the device denies the non-elevated token (failed reads
    /// zero-fill instead of failing; null power readings are included, because zero-fill
    /// replaces them — exactly what makes the failure indistinguishable from a genuine
    /// 0 W). Non-power sensors pass through unchanged (the collector consumes power
    /// only). Tests flip it between cycles; the #53 machine session is the grounding
    /// data (plausibility guard, ticket #78).
    /// </summary>
    public bool ZeroFillReads { get; set; }

    /// <summary>
    /// The injected device-probe outcome (ticket #79): what <see cref="ProbeRing0DeviceAccess"/>
    /// reports. Tests flip it between cycles — unlike the production monitor (which caches
    /// its probe: the token is fixed, no re-probing), the fake re-reads the property, so
    /// tests can exercise the collector's warn-once dedup independently. Default
    /// <see cref="Ring0DeviceAccess.Unknown"/> = indeterminate (fail-open: no warning).
    /// </summary>
    public Ring0DeviceAccess DeviceAccess { get; set; }

    /// <summary>Number of <see cref="Open"/> calls (the collector may call it every cycle; the outcome is stable).</summary>
    public int OpenCalls { get; private set; }

    /// <summary>Number of <see cref="ProbeRing0DeviceAccess"/> calls (the collector consults the probe only when a probe warning could fire — cpu scoping + the registry gate come first).</summary>
    public int ProbeCalls { get; private set; }

    /// <summary>Number of <see cref="Read"/> calls.</summary>
    public int ReadCalls { get; private set; }

    /// <summary>Number of <see cref="Close"/> calls.</summary>
    public int CloseCalls { get; private set; }

    /// <inheritdoc />
    public bool Open()
    {
        OpenCalls++;
        _open = _openSucceeds;
        return _open;
    }

    /// <inheritdoc />
    public string? UnavailableReason => _openSucceeds ? null : _unavailableReason ?? "fake: hardware API unavailable";

    /// <inheritdoc />
    public IReadOnlyList<MonitorHardware> Read()
    {
        ReadCalls++;
        if (!_open)
        {
            return [];
        }

        if (!ZeroFillReads)
        {
            return Hardware;
        }

        // Zero-fill mode (tickets #53/#78): mirror LHM's failure shape — every power
        // reading comes back as a fabricated 0.0 W (null readings included: zero-fill
        // replaces them). Non-power sensors pass through unchanged.
        return
        [
            .. Hardware.Select(node => node with
            {
                Sensors =
                [
                    .. node.Sensors.Select(sensor => sensor.Kind == MonitorSensorKind.Power
                        ? sensor with { Value = 0.0 }
                        : sensor),
                ],
            }),
        ];
    }

    /// <inheritdoc />
    public void Close()
    {
        CloseCalls++;
        _open = false;
    }

    /// <inheritdoc />
    public Ring0DeviceAccess ProbeRing0DeviceAccess()
    {
        ProbeCalls++;
        return DeviceAccess;
    }
}

/// <summary>
/// Programmable <see cref="IWmiSystemInfo"/> for the ticket #36 WMI-fallback tests:
/// the snapshot (or <c>null</c> = WMI unavailable, the degrade-silently case) is
/// injected; the read count lets tests pin the once-per-process query policy. The
/// fake implements the seam contract (never throws) — no real WMI is touched on any
/// OS (acceptance criterion: tests via seam/fake).
/// </summary>
internal sealed class FakeWmiSystemInfo : IWmiSystemInfo
{
    private readonly WmiSystemInfoSnapshot? _snapshot;

    /// <param name="snapshot">The snapshot <see cref="Read"/> returns; default <c>null</c> = WMI unavailable.</param>
    public FakeWmiSystemInfo(WmiSystemInfoSnapshot? snapshot = null)
    {
        _snapshot = snapshot;
    }

    /// <summary>Number of <see cref="Read"/> calls (the collector queries at most once per process, outcome included).</summary>
    public int ReadCalls { get; private set; }

    /// <inheritdoc />
    public WmiSystemInfoSnapshot? Read()
    {
        ReadCalls++;
        return _snapshot;
    }
}

/// <summary>Shorthand builders for fake hardware snapshots (keeps the collector tests readable).</summary>
internal static class HardwareFixture
{
    /// <summary>A healthy hardware node exposing <paramref name="sensors"/>.</summary>
    public static MonitorHardware Hardware(MonitorHardwareKind kind, string identifier, string name, params MonitorSensor[] sensors) =>
        new(kind, identifier, name, sensors);

    /// <summary>A hardware node that failed to refresh this cycle (no sensors, <c>UpdateFailed</c>).</summary>
    public static MonitorHardware FailedUpdate(MonitorHardwareKind kind, string identifier, string name) =>
        new(kind, identifier, name, [], UpdateFailed: true);

    public static MonitorSensor Temperature(string identifier, string name, double? value) =>
        new(MonitorSensorKind.Temperature, identifier, name, value);

    public static MonitorSensor Power(string identifier, string name, double? value) =>
        new(MonitorSensorKind.Power, identifier, name, value);

    public static MonitorSensor Fan(string identifier, string name, double? value) =>
        new(MonitorSensorKind.Fan, identifier, name, value);

    public static MonitorSensor Voltage(string identifier, string name, double? value) =>
        new(MonitorSensorKind.Voltage, identifier, name, value);
}
