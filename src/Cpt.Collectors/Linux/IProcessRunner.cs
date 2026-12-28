namespace Cpt.Collectors.Linux;

/// <summary>
/// Seam for running external commands (ticket #3): the GPU collector uses it to query
/// <c>nvidia-smi</c> exactly once per sampling cycle. Keeping it behind an interface lets
/// the tests run without ever spawning a real process (and without requiring NVIDIA
/// hardware to be present).
/// </summary>
public interface IProcessRunner
{
    /// <summary>
    /// Runs <paramref name="fileName"/> with <paramref name="arguments"/> and returns the
    /// captured standard output. Returns <c>null</c> — never throws — when the process
    /// could not be started (e.g. <c>nvidia-smi</c> not installed), exited non-zero, or
    /// exceeded <paramref name="timeout"/> (the process is killed in that case).
    /// </summary>
    /// <param name="fileName">Executable name or path (resolved via <c>PATH</c>).</param>
    /// <param name="arguments">Argument list (passed as-is; no shell, no quoting concerns).</param>
    /// <param name="timeout">Hard wall-clock limit; on expiry the process tree is killed.</param>
    /// <param name="cancellationToken">Shutdown token.</param>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was canceled (host shutdown) — shutdown is not a
    /// process failure and must propagate like everywhere else in the sampling pipeline.
    /// </exception>
    Task<string?> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default);
}
