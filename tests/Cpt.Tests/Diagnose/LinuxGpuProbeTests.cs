using Cpt.Collectors.Linux;
using Cpt.Host.Diagnose;
using Cpt.Tests.Collectors.Linux;

namespace Cpt.Tests.Diagnose;

/// <summary>
/// GPU probe (ticket #46): AMD card discovery (vendor gate, power1_average → power1_input →
/// device/power1_average fallback chain), the nvidia-smi presence/readability split (PATH
/// lookup vs. query) and the shared gpu-N.core_power instance numbering (AMD first, NVIDIA
/// rows continue — collector mirror). Process/filesystem seams are faked; nothing spawns.
/// </summary>
public class LinuxGpuProbeTests
{
    private const string FakeBin = "/fake/bin";

    private static LinuxGpuProbe CreateProbe(
        SysFsFixture fixture,
        IProcessRunner? processRunner = null,
        params string[] existingToolPaths) =>
        new(
            fixture.Reader,
            processRunner ?? new FakeProcessRunner(stdout: null),
            new FakeDiagnoseFilesystem(existingToolPaths),
            [FakeBin]);

    private static DiagnoseSection Probe(
        SysFsFixture fixture,
        IProcessRunner? processRunner = null,
        params string[] existingToolPaths) =>
        CreateProbe(fixture, processRunner, existingToolPaths).ProbeAsync().GetAwaiter().GetResult();

    private static void WriteAmdCard(SysFsFixture fixture, string card, string vendor = "0x1002")
    {
        fixture.WriteFile($"class/drm/{card}/device/vendor", vendor);
    }

    [Fact]
    public void Probe_NoDrmClassAndNoTool_VerdictExplainsBoth()
    {
        using var fixture = new SysFsFixture();

        var section = Probe(fixture);

        Assert.Equal("GPU power", section.Title);
        Assert.Contains("no class/drm class", section.Verdict);
        Assert.Contains("nvidia-smi not found on PATH", section.Verdict);
        Assert.Single(section.Sources);
        Assert.Equal("nvidia-smi", section.Sources[0].Name);
        Assert.Equal(DiagnoseSourceStatus.Absent, section.Sources[0].Status);
    }

    [Fact]
    public void Probe_DrmClassWithoutAmdCards_SaysSo()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/drm/card0/device/vendor", "0x10de"); // NVIDIA card — smi's territory

        var section = Probe(fixture);

        Assert.Contains("no amdgpu cards found", section.Verdict);
        Assert.DoesNotContain(section.Sources, source => source.Name.Contains("card0"));
    }

    [Fact]
    public void Probe_AmdCard_AveragedPowerPreferred()
    {
        using var fixture = new SysFsFixture();
        WriteAmdCard(fixture, "card0");
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon0/power1_average", "15000000");
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon0/power1_input", "14000000");

        var section = Probe(fixture);

        var card = Assert.Single(section.Sources, source => source.Name.StartsWith("card0"));
        Assert.Equal(DiagnoseSourceStatus.Readable, card.Status);
        Assert.Equal(["gpu-0.core_power"], card.Keys);
        Assert.Contains("power1_average", card.Detail);
    }

    [Fact]
    public void Probe_AmdCard_FallsBackToInstantaneousPower()
    {
        using var fixture = new SysFsFixture();
        WriteAmdCard(fixture, "card0");
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon0/power1_input", "14000000");

        var section = Probe(fixture);

        var card = Assert.Single(section.Sources, source => source.Name.StartsWith("card0"));
        Assert.Equal(DiagnoseSourceStatus.Readable, card.Status);
        Assert.Contains("power1_input", card.Detail);
    }

    [Fact]
    public void Probe_AmdCard_FallsBackToTicketLiteralPath()
    {
        using var fixture = new SysFsFixture();
        WriteAmdCard(fixture, "card0");
        fixture.WriteFile("class/drm/card0/device/power1_average", "9000000"); // no hwmon device

        var section = Probe(fixture);

        var card = Assert.Single(section.Sources, source => source.Name.StartsWith("card0"));
        Assert.Equal(DiagnoseSourceStatus.Readable, card.Status);
        Assert.Equal(["gpu-0.core_power"], card.Keys);
    }

    [Fact]
    public void Probe_AmdCardWithoutReadablePower_KeepsItsIndexSlot()
    {
        // Collector fidelity: an unreadable AMD card still occupies gpu-0 — the NVIDIA row
        // continues at gpu-1.
        using var fixture = new SysFsFixture();
        WriteAmdCard(fixture, "card0"); // no power files at all
        var processRunner = new FakeProcessRunner("42.5");
        var section = Probe(fixture, processRunner, $"{FakeBin}/nvidia-smi");

        var card = Assert.Single(section.Sources, source => source.Name.StartsWith("card0"));
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, card.Status);
        var gpu = Assert.Single(section.Sources, source => source.Name.StartsWith("gpu 1"));
        Assert.Equal(["gpu-1.core_power"], gpu.Keys); // instance 1 — the card took 0
    }

    [Fact]
    public void Probe_CardWithoutVendorFile_IsSkipped()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon0/power1_average", "1"); // no vendor file

        var section = Probe(fixture);

        Assert.DoesNotContain(section.Sources, source => source.Name.Contains("card0"));
        Assert.Contains("no amdgpu cards found", section.Verdict);
    }

    [Fact]
    public void Probe_NvidiaSmiPresent_ReadableRowsContinueTheIndexing()
    {
        using var fixture = new SysFsFixture();
        WriteAmdCard(fixture, "card0");
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon0/power1_average", "15000000");
        var processRunner = new FakeProcessRunner("42.5\n60.25");

        var section = Probe(fixture, processRunner, $"{FakeBin}/nvidia-smi");

        // Assert the query shape (power.draw only — see LinuxGpuProbe remarks).
        var call = Assert.Single(processRunner.Calls);
        Assert.Equal("nvidia-smi", call.FileName);
        Assert.Contains("--query-gpu=power.draw", call.Arguments);
        Assert.Contains("--format=csv,noheader,nounits", call.Arguments);

        // Labels carry the INSTANCE index (card0 took gpu-0, so the NVIDIA rows are 1 and 2).
        var gpu1 = Assert.Single(section.Sources, source => source.Name == "gpu 1 (nvidia-smi)");
        var gpu2 = Assert.Single(section.Sources, source => source.Name == "gpu 2 (nvidia-smi)");
        Assert.Equal(["gpu-1.core_power"], gpu1.Keys);
        Assert.Equal(["gpu-2.core_power"], gpu2.Keys);
        Assert.Contains("2/2 GPU(s) power readable", section.Verdict);
    }

    [Fact]
    public void Probe_NvidiaSmiUnsupportedField_IsPresentNotReadable()
    {
        using var fixture = new SysFsFixture();
        var processRunner = new FakeProcessRunner("[Not Supported]");

        var section = Probe(fixture, processRunner, $"{FakeBin}/nvidia-smi");

        var gpu = Assert.Single(section.Sources, source => source.Name.StartsWith("gpu 0"));
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, gpu.Status);
        Assert.Contains("[Not Supported]", gpu.Detail);
        Assert.Empty(gpu.Keys);
    }

    [Fact]
    public void Probe_NvidiaSmiPresentButQueryFails_IsUnavailable()
    {
        using var fixture = new SysFsFixture();
        var processRunner = new FakeProcessRunner(stdout: null); // tool exists, query fails

        var section = Probe(fixture, processRunner, $"{FakeBin}/nvidia-smi");

        var tool = Assert.Single(section.Sources, source => source.Name == "nvidia-smi");
        Assert.Equal(DiagnoseSourceStatus.Unavailable, tool.Status);
        Assert.Contains("query failed", tool.Detail);
        Assert.Contains($"present ({FakeBin}/nvidia-smi)", section.Verdict);
    }

    [Fact]
    public void Probe_NvidiaSmiAbsent_NeverSpawns()
    {
        using var fixture = new SysFsFixture();
        var processRunner = new FakeProcessRunner("42.5");

        var section = Probe(fixture, processRunner); // tool NOT on the fake PATH

        Assert.Empty(processRunner.Calls); // presence decided by the PATH lookup, not by spawning
        Assert.Equal(DiagnoseSourceStatus.Absent, Assert.Single(section.Sources).Status);
    }

    [Fact]
    public async Task Probe_PathLookup_UsesLinuxSeparatorsOnAnyHost()
    {
        // Regression pin (PR #51's first Windows CI run): the PATH lookup must join
        // directory + tool name with LINUX separators on ANY host. Path.Combine is
        // host-dependent — on a Windows test host it queried "/fake/bin\nvidia-smi"
        // (backslash), missed the slash-registered path (FakeDiagnoseFilesystem
        // matches exactly) and reported the tool Absent. This pin records the query
        // string: it fails on a Windows host with the old join and passes on every
        // host with the Linux-separator join.
        using var fixture = new SysFsFixture();
        var filesystem = new FakeDiagnoseFilesystem($"{FakeBin}/nvidia-smi");
        var probe = new LinuxGpuProbe(fixture.Reader, new FakeProcessRunner(stdout: null), filesystem, [FakeBin]);

        var section = await probe.ProbeAsync();

        Assert.Equal([$"{FakeBin}/nvidia-smi"], filesystem.Queries); // the exact Linux-separator join — no host artifact
        var tool = Assert.Single(section.Sources, source => source.Name == "nvidia-smi");
        Assert.Equal(DiagnoseSourceStatus.Unavailable, tool.Status); // found via the lookup (the fake query then fails)
    }
}
