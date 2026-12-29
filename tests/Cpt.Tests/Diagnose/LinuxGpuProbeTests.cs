using Cpt.Collectors.Linux;
using Cpt.Host.Diagnose;
using Cpt.Tests.Collectors.Linux;

namespace Cpt.Tests.Diagnose;

/// <summary>
/// GPU probe (ticket #46): AMD card discovery (vendor gate, power1_average → power1_input →
/// device/power1_average fallback chain), the nvidia-smi presence/readability split (PATH
/// lookup vs. query) and the shared gpu-N.core_power instance numbering (AMD first, NVIDIA
/// rows continue — collector mirror). Driver-aware reporting (ticket #64): the radeon card
/// is labeled by its hwmon chip name (never the generic "(amdgpu)"), a chip-nameless AMD
/// card falls back to the vendor-level label, and nouveau cards are surfaced as
/// deliberately-not-collected lines that carry no keys and consume no instance index.
/// Process/filesystem seams are faked; nothing spawns.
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

    private static void WriteAmdCard(SysFsFixture fixture, string card, string vendor = "0x1002", string? chip = "amdgpu")
    {
        fixture.WriteFile($"class/drm/{card}/device/vendor", vendor);
        if (chip is not null)
        {
            // The hwmon chip the driver registers — the probe's driver evidence (ticket #64).
            fixture.WriteFile($"class/drm/{card}/device/hwmon/hwmon0/name", chip);
        }
    }

    /// <summary>
    /// Writes a radeon-style card fixture (ticket #32 verified shape — mirrors
    /// GpuCollectorTests.WriteRadeonCard): AMD PCI vendor (0x1002 — the card IS discovered
    /// by the AMD path) plus the hwmon chip the radeon driver registers, with its real
    /// attribute families — temperature, PWM, frequency, voltage — and NO power file: the
    /// chip carries no power channel, so there is no power sysfs to read.
    /// </summary>
    private static void WriteRadeonCard(SysFsFixture fixture, string card)
    {
        fixture.WriteFile($"class/drm/{card}/device/vendor", "0x1002");
        fixture.WriteFile($"class/drm/{card}/device/hwmon/hwmon0/name", "radeon");
        fixture.WriteFile($"class/drm/{card}/device/hwmon/hwmon0/temp1_input", "61000");
        fixture.WriteFile($"class/drm/{card}/device/hwmon/hwmon0/pwm1", "128");
        fixture.WriteFile($"class/drm/{card}/device/hwmon/hwmon0/freq1_input", "840000000");
        fixture.WriteFile($"class/drm/{card}/device/hwmon/hwmon0/in0_input", "1050");
    }

    /// <summary>
    /// Writes a nouveau-style card fixture (ticket #32 verified shape — mirrors
    /// GpuCollectorTests.WriteNouveauCard): NVIDIA PCI vendor (0x10de — not the AMD path)
    /// with the nouveau hwmon chip. On cards WITH current-sensing circuitry
    /// (<paramref name="iccsense"/>) the chip additionally exposes the power channel the
    /// driver really provides — the gpu collector still never discovers 0x10de cards, so
    /// that file is deliberately never read (#32 documented gap; #64 surfaces the line).
    /// <para>
    /// The chip registers REGARDLESS of iccsense (kernel fact confirmed for #64 M3,
    /// v6.12 drivers/gpu/drm/nouveau/nouveau_hwmon.c): nouveau_hwmon_init's guard is
    /// <c>!iccsense &amp;&amp; !therm &amp;&amp; !volt</c> — a nouveau-bound card always
    /// has therm/volt, so the "nouveau" chip is always there; iccsense gates only the
    /// power CHANNEL's visibility (nouveau_power_is_visible), not the chip's registration
    /// (kernel docs corroborate: the i2c external monitoring chips nouveau cannot access
    /// are exactly the iccsense current-sensing chips).
    /// </para>
    /// </summary>
    private static void WriteNouveauCard(SysFsFixture fixture, string card, bool iccsense = false)
    {
        fixture.WriteFile($"class/drm/{card}/device/vendor", "0x10de");
        fixture.WriteFile($"class/drm/{card}/device/hwmon/hwmon0/name", "nouveau");
        fixture.WriteFile($"class/drm/{card}/device/hwmon/hwmon0/temp1_input", "52000");
        fixture.WriteFile($"class/drm/{card}/device/hwmon/hwmon0/fan1_input", "2100");
        if (iccsense)
        {
            fixture.WriteFile($"class/drm/{card}/device/hwmon/hwmon0/power1_input", "65000000"); // µW — the kernel DOES create this on iccsense cards
        }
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
        fixture.WriteFile("class/drm/card0/device/vendor", "0x10de"); // NVIDIA card WITHOUT a nouveau hwmon chip — proprietary-driver territory (nvidia-smi)

        var section = Probe(fixture);

        Assert.Contains("no amdgpu cards found", section.Verdict);
        Assert.DoesNotContain(section.Sources, source => source.Name.Contains("card0")); // 0x10de without the nouveau chip is not a nouveau card — the smi path owns it (#64)
        Assert.DoesNotContain("Nouveau:", section.Verdict); // …and no nouveau verdict fragment either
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
        WriteAmdCard(fixture, "card0", chip: null); // no hwmon device at all — the literal path is the only power source
        fixture.WriteFile("class/drm/card0/device/power1_average", "9000000");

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

    // ---- Ticket #64: driver-aware labeling + nouveau surfacing ----

    [Fact]
    public void Probe_RadeonCard_LabeledRadeon_NotReadableWithGapReason()
    {
        // Defect 1 (issue #64): a radeon card — also PCI 0x1002 — was labeled "(amdgpu)".
        // The label now names the driver the hwmon chip evidence carries; the reason is the
        // #32 structural truth (no power channel on the chip), and the card keeps its index
        // slot — the collector discovers 0x1002 cards too (mirror).
        using var fixture = new SysFsFixture();
        WriteRadeonCard(fixture, "card0");
        var processRunner = new FakeProcessRunner("42.5");

        var section = Probe(fixture, processRunner, $"{FakeBin}/nvidia-smi");

        var card = Assert.Single(section.Sources, source => source.Name.StartsWith("card0"));
        Assert.Equal("card0 (radeon)", card.Name);
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, card.Status);
        Assert.Contains("no power channel", card.Detail);
        Assert.Contains("ticket #32", card.Detail);
        Assert.Empty(card.Keys); // no keys — the collector publishes nothing for a radeon card
        var gpu = Assert.Single(section.Sources, source => source.Name.StartsWith("gpu 1"));
        Assert.Equal(["gpu-1.core_power"], gpu.Keys); // the radeon card took gpu-0 (collector mirror)
        Assert.Contains("AMD: 1 card(s) — 0 power readable", section.Verdict); // the verdict still counts it as AMD
    }

    [Fact]
    public void Probe_AmdCardWithoutChipName_FallsBackToVendorLevelLabel()
    {
        // No hwmon chip name → no driver evidence: the label stays at the PCI vendor level
        // ("(AMD)") instead of claiming "(amdgpu)" — the #64 misleading-label class.
        using var fixture = new SysFsFixture();
        WriteAmdCard(fixture, "card0", chip: null);
        fixture.WriteFile("class/drm/card0/device/power1_average", "9000000"); // no hwmon device

        var section = Probe(fixture);

        var card = Assert.Single(section.Sources, source => source.Name.StartsWith("card0"));
        Assert.Equal("card0 (AMD)", card.Name);
        Assert.Equal(DiagnoseSourceStatus.Readable, card.Status);
        Assert.Equal(["gpu-0.core_power"], card.Keys);
    }

    [Fact]
    public void Probe_NouveauCard_SurfacedNotCollectedWithGapReason()
    {
        // Defect 2 (issue #64): a nouveau user saw only "AMD: no amdgpu cards found" +
        // nvidia-smi ABSENT — no GPU line explaining why nothing is collected. The card is
        // now surfaced as deliberately-not-collected, carrying the #32 documented-gap
        // reason (iccsense-only power + the nvidia-smi exclusivity).
        using var fixture = new SysFsFixture();
        WriteNouveauCard(fixture, "card0"); // typical non-iccsense shape

        var section = Probe(fixture);

        var card = Assert.Single(section.Sources, source => source.Name.StartsWith("card0"));
        Assert.Equal("card0 (nouveau)", card.Name);
        Assert.Equal(DiagnoseSourceStatus.PresentNotCollected, card.Status);
        Assert.Empty(card.Keys); // no keys — the collector never discovers 0x10de
        Assert.Contains("iccsense", card.Detail);
        Assert.Contains("ticket #32", card.Detail);
        Assert.Contains("Nouveau: 1 card(s)", section.Verdict);
        Assert.Contains("no amdgpu cards found", section.Verdict); // the AMD verdict stays true
    }

    [Fact]
    public void Probe_NouveauIccsenseCard_PowerPresent_StillNotCollected()
    {
        // The kernel DOES expose power1_input on iccsense cards — the #32 decision is to
        // leave it uncollected (deliberate gap). The probe must not read or claim it.
        using var fixture = new SysFsFixture();
        WriteNouveauCard(fixture, "card0", iccsense: true);

        var section = Probe(fixture);

        var card = Assert.Single(section.Sources, source => source.Name.StartsWith("card0"));
        Assert.Equal(DiagnoseSourceStatus.PresentNotCollected, card.Status);
        Assert.Empty(card.Keys);
        Assert.Contains("iccsense", card.Detail); // the reason names the hardware gate
    }

    [Fact]
    public void Probe_NouveauCard_ConsumesNoInstanceIndex()
    {
        // The nouveau line is purely informational: GpuCollector never discovers 0x10de, so
        // the line consumes no instance index — the nvidia-smi row stays gpu-0 (collector
        // mirror; the dry-run key space is untouched).
        using var fixture = new SysFsFixture();
        WriteNouveauCard(fixture, "card0");
        var processRunner = new FakeProcessRunner("42.5");

        var section = Probe(fixture, processRunner, $"{FakeBin}/nvidia-smi");

        var gpu = Assert.Single(section.Sources, source => source.Name == "gpu 0 (nvidia-smi)");
        Assert.Equal(["gpu-0.core_power"], gpu.Keys);
        Assert.Contains("Nouveau: 1 card(s)", section.Verdict);
    }

    [Fact]
    public void Probe_MixedRadeonAmdNouveauTree_HonestLabelsAndIndices()
    {
        // All three shapes in one tree: radeon takes gpu-0 unreadable (collector mirror),
        // amdgpu reads gpu-1, nouveau is an informational line with no slot — the nvidia-smi
        // row continues at gpu-2. Every label names the driver its hwmon chip carries.
        using var fixture = new SysFsFixture();
        WriteRadeonCard(fixture, "card0");
        WriteAmdCard(fixture, "card1");
        fixture.WriteFile("class/drm/card1/device/hwmon/hwmon0/power1_average", "15000000");
        WriteNouveauCard(fixture, "card2");
        var processRunner = new FakeProcessRunner("42.5");

        var section = Probe(fixture, processRunner, $"{FakeBin}/nvidia-smi");

        var radeon = Assert.Single(section.Sources, source => source.Name == "card0 (radeon)");
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, radeon.Status);
        Assert.Empty(radeon.Keys);
        var amd = Assert.Single(section.Sources, source => source.Name == "card1 (amdgpu)");
        Assert.Equal(DiagnoseSourceStatus.Readable, amd.Status);
        Assert.Equal(["gpu-1.core_power"], amd.Keys);
        var nouveau = Assert.Single(section.Sources, source => source.Name == "card2 (nouveau)");
        Assert.Equal(DiagnoseSourceStatus.PresentNotCollected, nouveau.Status);
        Assert.Empty(nouveau.Keys);
        var gpu = Assert.Single(section.Sources, source => source.Name == "gpu 2 (nvidia-smi)");
        Assert.Equal(["gpu-2.core_power"], gpu.Keys); // radeon took 0, amdgpu 1 — nouveau took nothing
        Assert.Contains("AMD: 2 card(s) — 1 power readable", section.Verdict);
        Assert.Contains("Nouveau: 1 card(s)", section.Verdict);
    }

    [Fact]
    public void Probe_10deCardWithoutNouveauChip_LeftToSmiPath()
    {
        // The handoff commitment (DiscoverCards' chip-name gate): a 0x10de card WITHOUT the
        // nouveau hwmon chip is not a nouveau card — this is the proprietary-driver reality
        // (no hwmon device at all; nvidia-smi owns the card). A future loosening (any 0x10de
        // → "nouveau") would slap an unearned driver claim on a proprietary-driver card —
        // the exact class #64 exists to prevent — and this test fails on it.
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/drm/card0/device/vendor", "0x10de"); // no hwmon device — proprietary-driver reality
        var processRunner = new FakeProcessRunner("42.5");

        var section = Probe(fixture, processRunner, $"{FakeBin}/nvidia-smi");

        Assert.DoesNotContain(section.Sources, source => source.Name.Contains("card0")); // no nouveau line
        Assert.DoesNotContain("Nouveau:", section.Verdict); // no nouveau verdict fragment
        var gpu = Assert.Single(section.Sources, source => source.Name == "gpu 0 (nvidia-smi)");
        Assert.Equal(["gpu-0.core_power"], gpu.Keys); // the smi line is unchanged — gpu-0 continues
        Assert.Contains("no amdgpu cards found", section.Verdict); // the AMD verdict stays true
    }

    [Fact]
    public void Probe_TwoNouveauCards_BothSurfacedAndCounted()
    {
        // Pins the surfacing loop + the pluralization arithmetic: two nouveau cards → two
        // per-card lines (each still key-free and index-free) + "Nouveau: 2 card(s) present".
        using var fixture = new SysFsFixture();
        WriteNouveauCard(fixture, "card0");
        WriteNouveauCard(fixture, "card1");

        var section = Probe(fixture);

        var cardLines = section.Sources.Where(source => source.Name.StartsWith("card")).ToList();
        Assert.Equal(["card0 (nouveau)", "card1 (nouveau)"], cardLines.Select(source => source.Name));
        Assert.All(cardLines, line =>
        {
            Assert.Equal(DiagnoseSourceStatus.PresentNotCollected, line.Status);
            Assert.Empty(line.Keys);
        });
        Assert.Contains("Nouveau: 2 card(s) present", section.Verdict);
    }
}
