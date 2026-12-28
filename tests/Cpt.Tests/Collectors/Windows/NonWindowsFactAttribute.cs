namespace Cpt.Tests.Collectors.Windows;

/// <summary>
/// Marks a <see cref="Fact"/> that asserts <b>non-Windows</b> behavior of the
/// LibreHardwareMonitor monitor (ticket #11): off-Windows the monitor must report
/// "unsupported OS" instead of touching hardware. On Windows the same ground is
/// covered by the contract tests in <see cref="LhmHardwareMonitorTests"/>, which run
/// on every platform — so the skip here is a visible, documented coverage boundary,
/// not a silent pass (same pattern as the Linux suite's
/// <c>ColonNameFactAttribute</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class NonWindowsFactAttribute : FactAttribute
{
    public NonWindowsFactAttribute()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip =
                "Asserts non-Windows behavior (the LHM monitor reports 'unsupported OS' there); " +
                "the Windows behavior is covered by the contract tests, which run on every platform.";
        }
    }
}
