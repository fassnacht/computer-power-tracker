using Cpt.Collectors.macOS;

namespace Cpt.Tests.Collectors.macOS;

/// <summary>
/// Shared test doubles for the macOS collector tests (ticket #12): a programmable
/// <see cref="IRootAccessProbe"/> with a call counter (the probe-once policy). The process
/// seam (<see cref="Cpt.Collectors.Linux.IProcessRunner"/>) and the capturing logger are
/// reused from the Linux test doubles (same assembly — the Windows suite's precedent for
/// reusing the Linux doubles). Unit tests never spawn a real powermetrics and never touch
/// real privileges: the production <see cref="RootAccessProbe"/> is exercised only by its
/// own gate test (see <see cref="RootAccessProbeTests"/>).
/// </summary>

/// <summary>
/// Programmable <see cref="IRootAccessProbe"/>: the root status is injected; the call
/// count lets tests assert the probe-once-per-process policy (the #79 rationale: the
/// token is fixed, so the collector must not re-probe every cycle).
/// </summary>
internal sealed class FakeRootAccessProbe : IRootAccessProbe
{
    private readonly bool _isRoot;
    private int _calls;

    /// <param name="isRoot">The injected root status (false = the normal non-elevated run).</param>
    public FakeRootAccessProbe(bool isRoot) => _isRoot = isRoot;

    /// <summary>How many times <see cref="IsRoot"/> was called.</summary>
    public int CallCount => Volatile.Read(ref _calls);

    /// <inheritdoc />
    public bool IsRoot()
    {
        Interlocked.Increment(ref _calls);
        return _isRoot;
    }
}
