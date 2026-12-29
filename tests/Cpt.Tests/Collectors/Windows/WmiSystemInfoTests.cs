using Cpt.Collectors.Windows;

namespace Cpt.Tests.Collectors.Windows;

/// <summary>
/// Contract tests for the production <see cref="WmiSystemInfo"/> (ticket #36): the
/// WMI basic-system-info seam behind the LHM-unavailable fallback. They run on EVERY
/// platform and assert only the seam contract — never throws, null on degradation,
/// well-formed snapshots — plus the non-Windows behavior (skipped on Windows via
/// <see cref="NonWindowsFactAttribute"/>). On the Windows CI leg the read hits real
/// WMI: whatever the runner exposes, only the contract shape is asserted (the same
/// policy as <see cref="LhmHardwareMonitorTests"/> on the real-hardware leg). The
/// collector-level fallback behavior is pinned by <see cref="LhmCollectorTests"/> via
/// the fake seam — no real WMI is needed anywhere in the test suite (acceptance).
/// </summary>
public class WmiSystemInfoTests
{
    [Fact]
    public void Read_NeverThrows_AndRepeatedReadsAgree()
    {
        // Contract on every OS: the read never throws, and repeated reads agree — the
        // identity is static (the collector's once-per-process fallback policy rests
        // on that stability). A failing/absent WMI degrades to null every time.
        var info = new WmiSystemInfo();

        var first = info.Read(); // never throws on any OS
        var second = info.Read();

        Assert.Equal(first, second);
        AssertShape(first);
        AssertShape(second);
    }

    [NonWindowsFact]
    public void Read_OffWindows_IsNull()
    {
        // WMI is Windows-only: off-Windows the OS gate short-circuits BEFORE any
        // System.Management type is touched (the LhmHardwareMonitor pattern, ticket #11)
        // — a query would throw PlatformNotSupportedException off-Windows (verified
        // empirically), and the fallback simply has nothing to say there.
        Assert.Null(new WmiSystemInfo().Read());
    }

    /// <summary>
    /// The snapshot contract: <c>null</c> fields mean "not reported" (never
    /// fabricated); a non-null field is trimmed and non-empty.
    /// </summary>
    private static void AssertShape(WmiSystemInfoSnapshot? snapshot)
    {
        if (snapshot is not { } info)
        {
            return;
        }

        foreach (var field in new[] { info.CpuModel, info.OsName })
        {
            Assert.True(field is null || !string.IsNullOrWhiteSpace(field), $"field must be null or non-empty: '{field}'");
        }
    }
}
