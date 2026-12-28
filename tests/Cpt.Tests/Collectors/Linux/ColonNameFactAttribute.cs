namespace Cpt.Tests.Collectors.Linux;

/// <summary>
/// Marks a <see cref="Fact"/> whose sysfs fixture uses <c>:</c> in directory or file names —
/// the real RAPL sysfs layout (<c>intel-rapl:0</c>, <c>intel-rapl:0:0</c>, <c>amd_rapl:0</c>).
/// <para>
/// Windows cannot host such names: Win32/NTFS reserves <c>:</c> (the NT object manager's
/// stream separator), and the <c>\\?\</c> extended-length prefix does not lift that either —
/// <c>Directory.CreateDirectory</c> fails with <c>IOException: The directory name is invalid</c>
/// (verified on the windows-latest CI leg of PR #34, run 52306751161).
/// </para>
/// <para>
/// The Linux collectors are Linux-only in production; these layout tests run with full
/// fidelity on the ubuntu CI leg (and on macOS dev machines, which also allow <c>:</c> in
/// names). On Windows the test reports as SKIPPED with this reason instead of failing — a
/// visible, documented coverage boundary, not a silent pass.
/// </para>
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ColonNameFactAttribute : FactAttribute
{
    public ColonNameFactAttribute()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip =
                "Fixture uses ':' in sysfs names (real RAPL layout), which Win32/NTFS cannot " +
                "represent — not even via the \\\\?\\ extended-length prefix (IOException: " +
                "'The directory name is invalid'). Covered with full fidelity on the ubuntu CI leg.";
        }
    }
}
