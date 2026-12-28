using Cpt.Collectors.Linux;

namespace Cpt.Tests.Collectors.Linux;

/// <summary>
/// The default <see cref="IProcessRunner"/> against a real, harmless process (<c>dotnet</c> —
/// present on every CI runner): success, non-zero exit, missing executable, timeout and
/// cancellation. The collectors themselves never spawn anything (they use
/// <see cref="FakeProcessRunner"/>); only this class exercises the real seam.
/// </summary>
public class ProcessRunnerTests
{
    private static readonly TimeSpan GenerousTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task RunAsync_SuccessfulProcess_ReturnsStdout()
    {
        var runner = new ProcessRunner();

        var stdout = await runner.RunAsync("dotnet", ["--version"], GenerousTimeout);

        Assert.NotNull(stdout);
        Assert.Contains(stdout, char.IsDigit); // e.g. "10.0.103"
    }

    [Fact]
    public async Task RunAsync_NonZeroExit_ReturnsNull()
    {
        var runner = new ProcessRunner();

        // dotnet rejects unknown options with exit code 1 (all platforms).
        var stdout = await runner.RunAsync("dotnet", ["--badopt-flag"], GenerousTimeout);

        Assert.Null(stdout);
    }

    [Fact]
    public async Task RunAsync_MissingExecutable_ReturnsNull_NeverThrows()
    {
        var runner = new ProcessRunner();

        var stdout = await runner.RunAsync("cpt-no-such-executable-xyz", [], GenerousTimeout);

        Assert.Null(stdout);
    }

    [Fact]
    public async Task RunAsync_SlowProcess_ExceedingTimeout_IsKilled_ReturnsNull()
    {
        var runner = new ProcessRunner();

        // The dotnet CLI cannot start within 1 ms, so the timeout path (kill + null) is hit
        // deterministically.
        var stdout = await runner.RunAsync("dotnet", ["--version"], TimeSpan.FromMilliseconds(1));

        Assert.Null(stdout);
    }

    [Fact]
    public async Task RunAsync_CanceledToken_Throws_InsteadOfReturningNull()
    {
        var runner = new ProcessRunner();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // Host shutdown must propagate (the sampling loop treats it as shutdown, not failure).
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => runner.RunAsync("dotnet", ["--version"], GenerousTimeout, cts.Token));
    }

    [Fact]
    public async Task RunAsync_InvalidArguments_Throw()
    {
        var runner = new ProcessRunner();

        await Assert.ThrowsAsync<ArgumentException>(() => runner.RunAsync("", [], GenerousTimeout));
        await Assert.ThrowsAsync<ArgumentNullException>(() => runner.RunAsync("dotnet", null!, GenerousTimeout));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => runner.RunAsync("dotnet", [], TimeSpan.Zero));
    }
}
