using Cpt.Collectors.macOS;
using Cpt.Tests.Collectors.macOS;
using Cpt.Host.Diagnose;

namespace Cpt.Tests.Diagnose;

/// <summary>
/// macOS SoC power probe (ticket #111 — the diagnose mirror of <c>PowerMetricsCollector</c>'s
/// root gate): the root check drives the verdict — root → powermetrics reachable (the
/// cpu/gpu dry-run keys the elevated collector would publish), non-root → the
/// present-but-not-readable remedy path (elevated run; the LaunchDaemon service mode is
/// planned, #113; the whole-system power sensor is unaffected — #118). The root status is
/// injected through the collector's own <see cref="IRootAccessProbe"/> seam — never real
/// privileges.
/// </summary>
public class MacOSPowerMetricsProbeTests
{
    [Fact]
    public async Task ProbeAsync_Root_ReportsTheSoCSourceReachable_WithTheCollectorKeys()
    {
        var rootAccess = new FakeRootAccessProbe(isRoot: true);
        var probe = new MacOSPowerMetricsProbe(rootAccess);

        var section = await probe.ProbeAsync();

        Assert.Equal("macOS SoC power (powermetrics)", probe.SectionTitle);
        Assert.Equal(probe.SectionTitle, section.Title);

        var source = Assert.Single(section.Sources);
        Assert.Equal("powermetrics", source.Name);
        Assert.Equal(DiagnoseSourceStatus.Readable, source.Status);
        // The keys mirror PowerMetricsCollector exactly: one Apple Silicon SoC → index 0,
        // the sanitized labels (the collector's rule — SensorKeys scheme).
        Assert.Equal(["cpu-0.cpu_power", "gpu-0.gpu_power"], source.Keys);
        Assert.Contains("runs as root", source.Detail);
        Assert.Contains("energy-model estimates", source.Detail); // not metrology — said honestly

        Assert.Contains("runs as root", section.Verdict);
        Assert.Contains("reachable", section.Verdict);
    }

    [Fact]
    public async Task ProbeAsync_NotRoot_ReportsTheRemedyPath_WithoutKeys()
    {
        var rootAccess = new FakeRootAccessProbe(isRoot: false);
        var probe = new MacOSPowerMetricsProbe(rootAccess);

        var section = await probe.ProbeAsync();

        var source = Assert.Single(section.Sources);
        Assert.Equal("powermetrics", source.Name);
        // The tool exists (it ships with macOS) — the READING is permission-gated: the
        // status the formatter's permissions hint keys off.
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, source.Status);
        Assert.Empty(source.Keys);

        // The remedy chain: the superuser gate, the elevated-run remedy, the planned
        // LaunchDaemon service (#113) and the unprivileged exception (#118).
        Assert.Contains("must be invoked as the superuser", source.Detail);
        Assert.Contains("sudo", source.Detail);
        Assert.Contains("#113", source.Detail);
        Assert.Contains("system-0.system_power", source.Detail);
        Assert.Contains("#118", source.Detail);

        Assert.Contains("not root", section.Verdict);
        Assert.Contains("not collected", section.Verdict);
    }

    [Fact]
    public async Task ProbeAsync_RootStatusIsProbedOnce()
    {
        // The #79 rationale: the process token is fixed — probe once per run, never re-probe.
        var rootAccess = new FakeRootAccessProbe(isRoot: false);
        var probe = new MacOSPowerMetricsProbe(rootAccess);

        await probe.ProbeAsync();
        await probe.ProbeAsync();

        Assert.Equal(2, rootAccess.CallCount); // one call per probe run (not per call inside a run)
    }

    [Fact]
    public async Task ProbeAsync_CanceledToken_Propagates()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => new MacOSPowerMetricsProbe(new FakeRootAccessProbe(isRoot: true)).ProbeAsync(cts.Token));
    }

    [Fact]
    public void Constructor_NullRootAccess_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new MacOSPowerMetricsProbe(null!));
    }
}
