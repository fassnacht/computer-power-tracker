using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Cpt.Collectors.macOS;

/// <summary>
/// Production <see cref="IRootAccessProbe"/> on top of libc's <c>geteuid()</c> (ticket
/// #12): the effective uid is THE privilege check — sudo and a root LaunchDaemon (#113)
/// both run with euid 0, and powermetrics' superuser gate keys off the same status.
/// <para>
/// <b>Non-macOS safety (the WmiSystemInfo/Ring0DeviceProbe pattern, tickets #36/#79):</b>
/// the <see cref="DllImport"/> is invoked only behind an <see cref="OperatingSystem.IsMacOS"/>
/// gate plus <c>[MethodImpl(NoInlining)]</c> — a non-macOS process never JIT-compiles the
/// call, and merely resolving this class off-macOS stays safe (the gate short-circuits to
/// <c>false</c>; the macOS registration that constructs it runs only on macOS anyway).
/// The library resolution is verified on the #12 spike host (macOS 27): "libc" loads and
/// <c>geteuid</c> resolves (returning the process's real euid).
/// </para>
/// <para>
/// <b>Graceful degradation:</b> <see cref="IsRoot"/> never throws (the seam contract).
/// libc is loaded by the runtime itself — a failure here means a broken environment; it
/// degrades to <c>false</c> (not root), the conservative outcome: the collector then emits
/// its documented elevation warning instead of attempting a tool run that would fail
/// cryptically. Never the reverse — assuming root on an indeterminate status would
/// suppress the warning AND spawn a doomed powermetrics run every cycle.
/// </para>
/// </summary>
public sealed class RootAccessProbe : IRootAccessProbe
{
    /// <inheritdoc />
    public bool IsRoot()
    {
        if (!OperatingSystem.IsMacOS())
        {
            // The collector is registered macOS-only; off-macOS there is nothing to
            // probe (powermetrics is a macOS tool) — degrade to "not root".
            return false;
        }

        return IsMacOsRoot();
    }

    // The ONLY member that touches the platform API — called exclusively after the
    // OperatingSystem.IsMacOS() gate, and NoInlining so the pattern does not rest on
    // inlining heuristics (the WmiSystemInfo pattern, ticket #36). The method keeps the
    // C symbol's name (the CreateFileW/CloseHandle precedent on the Windows side).
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsMacOsRoot()
    {
        try
        {
            return geteuid() == 0;
        }
        catch (Exception)
        {
            // DllNotFoundException / EntryPointNotFoundException and friends:
            // indeterminate — degrade to not-root (never throws; the class remarks
            // explain why that is the conservative side).
            return false;
        }
    }

    [DllImport("libc")]
    private static extern int geteuid();
}
