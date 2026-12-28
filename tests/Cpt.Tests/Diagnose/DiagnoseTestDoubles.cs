using Cpt.Host.Diagnose;

namespace Cpt.Tests.Diagnose;

/// <summary>
/// Shared test doubles for the diagnose probes (ticket #46): a programmable
/// <see cref="IDiagnoseFilesystem"/>, a canned <see cref="IBatteryStatusProbe"/>, a
/// throwing <see cref="IDiagnoseProbe"/> (runner degradation) and a Unix-only fact
/// attribute. The sysfs/process/monitor doubles are reused from the collector test
/// suites (same assembly): <c>SysFsFixture</c>, <c>FakeProcessRunner</c>,
/// <c>FakeHardwareMonitor</c>, <c>HardwareFixture</c>. No mocking frameworks — same
/// approach as the rest of the suite.
/// </summary>

/// <summary>
/// Programmable <see cref="IDiagnoseFilesystem"/>: a set of existing paths (everything else
/// is absent) plus a call log so the PATH lookup can be asserted.
/// </summary>
internal sealed class FakeDiagnoseFilesystem : IDiagnoseFilesystem
{
    private readonly HashSet<string> _existing;

    /// <param name="existingPaths">Paths that exist (exact string match).</param>
    public FakeDiagnoseFilesystem(params string[] existingPaths) =>
        _existing = new HashSet<string>(existingPaths, StringComparer.Ordinal);

    /// <summary>Recorded existence queries in order.</summary>
    public List<string> Queries { get; } = [];

    /// <inheritdoc />
    public bool FileExists(string path)
    {
        Queries.Add(path);
        return _existing.Contains(path);
    }
}

/// <summary>Canned <see cref="IBatteryStatusProbe"/> result.</summary>
internal sealed class FakeBatteryStatusProbe(BatteryStatus status) : IBatteryStatusProbe
{
    public int ProbeCalls { get; private set; }

    public BatteryStatus Probe()
    {
        ProbeCalls++;
        return status;
    }
}

/// <summary>Canned <see cref="IDiagnoseProbe"/> result (runner assembly tests).</summary>
internal sealed class StubProbe(string title, DiagnoseSection section) : IDiagnoseProbe
{
    public string SectionTitle => title;

    public Task<DiagnoseSection> ProbeAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(section);
}

/// <summary>
/// A probe that throws — the runner must degrade it into a report section instead of
/// crashing the one-shot diagnosis (belt-and-braces guard; probes are defensive by contract).
/// </summary>
internal sealed class ThrowingProbe : IDiagnoseProbe
{
    public string SectionTitle => "Throwing section";

    public Task<DiagnoseSection> ProbeAsync(CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("probe exploded on purpose");
}

/// <summary>
/// Marks a <see cref="Fact"/> that asserts behavior only reachable on Unix-like systems —
/// POSIX file permissions (chmod 000 → UnauthorizedAccessException) and the
/// <c>GetSystemPowerStatus</c> non-Windows gate. On Windows the test reports as SKIPPED
/// with this reason instead of failing — a visible, documented coverage boundary, the same
/// pattern as <c>ColonNameFactAttribute</c> / <c>NonWindowsFactAttribute</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class UnixOnlyFactAttribute : FactAttribute
{
    public UnixOnlyFactAttribute()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip =
                "Asserts Unix-only behavior (POSIX file permissions / the non-Windows gate of the " +
                "battery probe); covered on the ubuntu CI leg (and macOS dev machines).";
        }
    }
}
