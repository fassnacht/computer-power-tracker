using Cpt.Collectors.Windows;

namespace Cpt.Tests.Collectors.Windows;

/// <summary>
/// Contract tests for the production <see cref="LhmHardwareMonitor"/> (ticket #11).
/// They run on EVERY platform and assert only the seam contract — never throws,
/// consistent unavailable reason, empty reads while unopened — plus the non-Windows
/// behavior (skipped on Windows via <see cref="NonWindowsFactAttribute"/>, covered by
/// the contract tests there). On the Windows CI leg the open/read/close cycle exercises
/// real LibreHardwareMonitor on the runner VM: whatever the VM exposes (often very
/// little — no admin/driver access, drivers refusing even mid-refresh), only the seam
/// contract's invariants are asserted — never throws, consistent reason, contract-shaped
/// nodes (an update-failed node simply carries an empty sensor list).
/// </summary>
public class LhmHardwareMonitorTests
{
    [Fact]
    public void Open_AndClose_NeverThrow_AndReasonStaysConsistent()
    {
        var monitor = new LhmHardwareMonitor();

        var opened = monitor.Open(); // contract: never throws on any OS
        var openedAgain = monitor.Open(); // idempotent: same outcome, no re-open

        Assert.Equal(opened, openedAgain);
        if (opened)
        {
            Assert.Null(monitor.UnavailableReason);
        }
        else
        {
            Assert.False(string.IsNullOrWhiteSpace(monitor.UnavailableReason));
        }

        monitor.Close(); // never throws, idempotent
        monitor.Close();
    }

    [Fact]
    public void Read_BeforeOpen_ReturnsEmpty_AndCloseBeforeOpenIsSafe()
    {
        var monitor = new LhmHardwareMonitor();

        Assert.Empty(monitor.Read());
        monitor.Close(); // nothing to close — must not throw
    }

    [Fact]
    public void Ring0DriverInstalled_NeverThrows_AndIsStableAcrossCalls()
    {
        // Contract on every OS (ticket #53): the detection never throws, and repeated
        // reads agree (LHM caches the registry check in its static constructor; a failing
        // detection degrades to null every time). On Windows the value is true/false —
        // the collector warns only on false; the OS-specific expectations live below.
        var monitor = new LhmHardwareMonitor();
        try
        {
            var first = monitor.Ring0DriverInstalled;
            var second = monitor.Ring0DriverInstalled;
            Assert.Equal(first, second);
        }
        finally
        {
            monitor.Close();
        }
    }

    [Fact]
    public void ProbeRing0DeviceAccess_NeverThrows_AndIsStableAcrossCalls()
    {
        // Contract on every OS (ticket #79): the device probe never throws, and repeated
        // reads agree — the monitor caches the outcome (the process token is fixed, so the
        // probe runs at most once: no re-probing). On Windows the probe really opens the
        // PawnIO device (the runner has no PawnIO — typically Absent — but the contract
        // asserts stability, never a specific machine's device state). The collector warns
        // only on the classified outcomes; Unknown/NotApplicable never warn (fail-open).
        var monitor = new LhmHardwareMonitor();
        try
        {
            var first = monitor.ProbeRing0DeviceAccess();
            var second = monitor.ProbeRing0DeviceAccess();
            Assert.Equal(first, second);
        }
        finally
        {
            monitor.Close();
        }
    }

    [NonWindowsFact]
    public void ProbeRing0DeviceAccess_OffWindows_IsNotApplicable()
    {
        // Non-Windows: NotApplicable — the probe is Windows-only, and the Linux/macOS
        // paths must see zero behavior change (the collector never warns on NotApplicable;
        // the production probe is the only source of this outcome on non-Windows).
        var monitor = new LhmHardwareMonitor();

        Assert.Equal(Ring0DeviceAccess.NotApplicable, monitor.ProbeRing0DeviceAccess());

        monitor.Close();
    }

    [NonWindowsFact]
    public void Ring0DriverInstalled_OffWindows_IsNull()
    {
        // The LHM assembly cannot load off-Windows — the driver-health signal is not
        // applicable there (null = unknown/not-applicable → the collector never warns
        // on a non-Windows host).
        var monitor = new LhmHardwareMonitor();

        Assert.Null(monitor.Ring0DriverInstalled);

        monitor.Close();
    }

    [NonWindowsFact]
    public void Open_OnNonWindows_ReportsUnsupported_AndReadsEmpty()
    {
        // Off-Windows the LHM assembly cannot even load; the monitor must report the
        // OS limitation instead (the registration path is OS-gated, so this is the
        // belt-and-braces layer — e.g. a misconfigured DI graph).
        var monitor = new LhmHardwareMonitor();

        Assert.False(monitor.Open());
        Assert.Contains("Windows", monitor.UnavailableReason ?? string.Empty, StringComparison.Ordinal);
        Assert.Empty(monitor.Read());

        monitor.Close();
    }

    [NonWindowsFact]
    public void Open_FailureIsNotRetried_AndReadsStayEmpty()
    {
        var monitor = new LhmHardwareMonitor();

        Assert.False(monitor.Open());
        Assert.False(monitor.Open()); // cached failure — no second hardware open attempt
        Assert.Empty(monitor.Read()); // an unopened monitor reads nothing, ever

        monitor.Close();
    }

    [Fact]
    public void Read_AfterSuccessfulOpen_ReturnsContractShapedNodes()
    {
        // Runs the real open/read/close cycle on whatever OS this is. On the Windows
        // leg this is real hardware (or a degraded VM); the assertions are the seam
        // contract's invariants, not any specific machine's sensor set.
        var monitor = new LhmHardwareMonitor();
        try
        {
            if (!monitor.Open())
            {
                Assert.Empty(monitor.Read());
                return;
            }

            foreach (var node in monitor.Read())
            {
                Assert.NotNull(node.Name);

                // SafeText maps missing LHM strings to "" — the contract allows an empty
                // identifier (the collector falls back to the kind slug for roles), so
                // string content is asserted only where the mapping guarantees it.
                Assert.False(string.IsNullOrEmpty(node.Identifier) && node.UpdateFailed);

                if (node.UpdateFailed)
                {
                    // The contract (IHardwareMonitor.MonitorHardware) allows update-failed
                    // nodes on a degraded VM — the driver can refuse mid-refresh, not just
                    // at open: sensors are then empty and the node contributes no readings.
                    // The collector logs lhm:update-failed:{id} and keeps the group index.
                    Assert.Empty(node.Sensors);
                    continue;
                }

                Assert.NotEmpty(node.Identifier);

                foreach (var sensor in node.Sensors)
                {
                    Assert.NotEmpty(sensor.Identifier);
                    Assert.NotNull(sensor.Name);
                    // sensor.Value is null (hardware reported nothing) or a number —
                    // non-finite pass-through is filtered (with a logged reason) by the
                    // collector, not here; see LhmCollectorTests.
                }
            }
        }
        finally
        {
            monitor.Close();
        }
    }
}
