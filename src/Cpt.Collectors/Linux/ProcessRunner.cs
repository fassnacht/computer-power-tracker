using System.Diagnostics;

namespace Cpt.Collectors.Linux;

/// <summary>
/// Default <see cref="IProcessRunner"/>: runs the process directly (no shell), captures
/// stdout/stderr, and enforces a hard timeout by killing the process tree. Any failure to
/// start or run the process (missing executable, non-zero exit, timeout) degrades to
/// <c>null</c> so callers can skip gracefully; only cancellation of
/// <paramref name="cancellationToken"/> propagates (host shutdown is not a failure).
/// </summary>
public sealed class ProcessRunner : IProcessRunner
{
    /// <inheritdoc />
    public async Task<string?> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        ArgumentNullException.ThrowIfNull(arguments);
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "The process timeout must be positive.");
        }

        Process? process = null;
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true, // drain to avoid a full-buffer deadlock on chatty tools
                CreateNoWindow = true,
            };
            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            process = new Process { StartInfo = startInfo };
            process.Start();

            // Read both pipes concurrently with the wait: a process writing more than the
            // pipe buffer would otherwise block forever while we wait for its exit.
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            ObserveFaults(stdoutTask);
            ObserveFaults(stderrTask);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Timeout only (user cancellation propagates below): kill and report failure.
                TryKill(process);
                return null;
            }

            var stdout = await stdoutTask.ConfigureAwait(false);
            // stderrTask needs no await here: it completes with the process exit, and the
            // ObserveFaults continuations (attached at creation) cover any fault the
            // process disposal in finally could raise on a still-pending read (review m4).

            return process.ExitCode == 0 ? stdout : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Host shutdown: not a process failure — let the sampling loop see the cancellation,
            // but do not leave the started process behind.
            if (process is not null)
            {
                TryKill(process);
            }

            throw;
        }
        catch (Exception)
        {
            // Missing executable (Win32Exception), invalid operation, I/O error, …: the tool is
            // simply unavailable; callers skip the corresponding sensors.
            return null;
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception)
        {
            // Best effort: the process may have exited between the check and the kill.
        }
    }

    /// <summary>
    /// Routes a drain task's exceptions to observation (review m4): a pipe read that faults
    /// after the process is disposed (e.g. the timeout kill closing the pipes mid-read) would
    /// otherwise surface as an unobserved <see cref="ObjectDisposedException"/> on the
    /// finalizer thread. The <see cref="TaskContinuationOptions.OnlyOnFaulted"/> continuation
    /// touches <see cref="Task.Exception"/>, which marks it observed; healthy tasks never
    /// schedule it. Attached right after task creation, so every exit path (success, timeout,
    /// cancellation, failure) is covered without awaiting the tasks on the failure paths.
    /// </summary>
    private static void ObserveFaults(Task task) =>
        task.ContinueWith(
            static faulted => _ = faulted.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
}
