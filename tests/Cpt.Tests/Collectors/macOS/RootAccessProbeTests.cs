using Cpt.Collectors.macOS;

namespace Cpt.Tests.Collectors.macOS;

/// <summary>
/// The production root probe's gate (ticket #12): off-macOS it must report not-root
/// without touching the platform API — the WmiSystemInfo/Ring0DeviceProbe gate pattern
/// (tickets #36/#79), which also keeps resolving the registration off-macOS safe. The
/// macOS-side geteuid check is deliberately NOT pinned here: its value depends on the
/// shell the suite runs in (root vs non-root), and the real-hardware verification run
/// covers it end-to-end (a non-root host run fires the elevation warning — proof the
/// probe ran and answered). See <see cref="NonMacOsFactAttribute"/> for the coverage
/// boundary.
/// </summary>
public class RootAccessProbeTests
{
    [NonMacOsFact]
    public void IsRoot_OffMacOs_DegradesToNotRoot()
    {
        // The gate short-circuits before the DllImport — no platform API is touched, and
        // the seam's never-throw contract holds (the probe degrades to "not root", the
        // conservative side that produces the documented elevation warning).
        Assert.False(new RootAccessProbe().IsRoot());
    }
}
