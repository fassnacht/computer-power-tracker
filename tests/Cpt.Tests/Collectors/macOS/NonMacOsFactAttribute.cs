namespace Cpt.Tests.Collectors.macOS;

/// <summary>
/// Marks a <see cref="Fact"/> that asserts <b>non-macOS</b> behavior of the root probe
/// (ticket #12): off-macOS the probe must report "not root" instead of touching the
/// platform API (the WmiSystemInfo gate pattern, ticket #36). The macOS-side geteuid
/// check is a one-line syscall wrapper (verified on the #12 spike host) exercised
/// end-to-end by the real-hardware verification run — pinning the live value in a test
/// would be environment-dependent (root vs non-root shell), so the suite pins the gate
/// only, exactly like the Windows suite's <c>NonWindowsFactAttribute</c> pins the
/// off-Windows gate.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class NonMacOsFactAttribute : FactAttribute
{
    public NonMacOsFactAttribute()
    {
        if (OperatingSystem.IsMacOS())
        {
            Skip =
                "Asserts non-macOS behavior (the root probe reports 'not root' there); " +
                "the macOS path is exercised by the real-hardware verification run (ticket #12).";
        }
    }
}
