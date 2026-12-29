namespace Cpt.Collectors.macOS;

/// <summary>
/// Seam for the process's root (effective-uid-0) status (ticket #12): powermetrics — the
/// macOS CPU/GPU power source — must be invoked as the superuser (spike-verified on the
/// #12 target hardware: a non-root run exits 1 with "powermetrics must be invoked as the
/// superuser" and empty stdout), and the process token is fixed for the lifetime of the
/// process — so the collector probes once and caches the outcome (the #79 rationale: no
/// re-probing). Keeping it behind an interface lets the tests run without touching real
/// privileges, exactly like the other collector seams (the answer is a plain syscall here,
/// not a device probe like the Windows PawnIO case — ticket #79).
/// </summary>
public interface IRootAccessProbe
{
    /// <summary>
    /// Whether the current process runs as root (effective uid 0). Never throws — an
    /// indeterminate outcome degrades to <c>false</c> (not root), which produces the
    /// collector's documented elevation warning instead of a cryptic tool failure
    /// (see <see cref="RootAccessProbe"/> for why "not root" is the conservative side).
    /// </summary>
    bool IsRoot();
}
