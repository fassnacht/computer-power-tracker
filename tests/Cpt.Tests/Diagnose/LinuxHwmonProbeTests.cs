using Cpt.Host.Diagnose;
using Cpt.Tests.Collectors.Linux;

namespace Cpt.Tests.Diagnose;

/// <summary>
/// hwmon probe (ticket #46): power-input discovery, direct + computed (V×I) power keys,
/// chip → group mapping (nvme* → storage), per-group instance indices, the glitch rules and
/// the GPU-owned-chip handling (amdgpu/nvidia → GPU section; nouveau/radeon → the #32 gap).
/// Key derivation mirrors HwmonCollector — these tests pin that mirror.
/// </summary>
public class LinuxHwmonProbeTests
{
    private static DiagnoseSection Probe(SysFsFixture fixture) =>
        new LinuxHwmonProbe(fixture.Reader).ProbeAsync().GetAwaiter().GetResult();

    private static void WriteChip(SysFsFixture fixture, string device, string chip, params (string File, string Content)[] files)
    {
        fixture.WriteFile($"class/hwmon/{device}/name", chip);
        foreach (var (file, content) in files)
        {
            fixture.WriteFile($"class/hwmon/{device}/{file}", content);
        }
    }

    [Fact]
    public void Probe_NoHwmonClass_VerdictExplains()
    {
        using var fixture = new SysFsFixture();

        var section = Probe(fixture);

        Assert.Equal("Board & storage power (hwmon)", section.Title);
        Assert.Contains("not found", section.Verdict);
        Assert.Empty(section.Sources);
    }

    [Fact]
    public void Probe_DirectPowerInputs_YieldMotherboardKeys()
    {
        using var fixture = new SysFsFixture();
        WriteChip(fixture, "hwmon0", "nct6775",
            ("power1_input", "12500000"),
            ("power2_input", "3000000"),
            ("temp1_input", "45000")); // ignored like a label post-#45 (temp files are no longer sensor inputs)

        var section = Probe(fixture);

        Assert.Single(section.Sources);
        Assert.Equal("hwmon0 (nct6775)", section.Sources[0].Name);
        Assert.Equal(DiagnoseSourceStatus.Readable, section.Sources[0].Status);
        Assert.Equal(["motherboard-0.power1", "motherboard-0.power2"], section.Sources[0].Keys);
        Assert.Contains("2 power sensor(s) readable", section.Sources[0].Detail);
    }

    [Fact]
    public void Probe_NvmeChip_MapsToStorageGroup()
    {
        using var fixture = new SysFsFixture();
        WriteChip(fixture, "hwmon0", "nvme0", ("power1_input", "5000000"));

        var section = Probe(fixture);

        Assert.Single(section.Sources);
        Assert.Equal(["storage-0.power1"], section.Sources[0].Keys);
    }

    [Fact]
    public void Probe_ComputedPower_VoltageTimesCurrent()
    {
        // Same-indexed pairing (hwmon convention on Super I/O chips): curr1 × in1 → power1.
        using var fixture = new SysFsFixture();
        WriteChip(fixture, "hwmon0", "nct6775",
            ("in1_input", "12000"),
            ("curr1_input", "2000"));

        var section = Probe(fixture);

        Assert.Single(section.Sources);
        Assert.Equal(DiagnoseSourceStatus.Readable, section.Sources[0].Status);
        Assert.Equal(["motherboard-0.power1"], section.Sources[0].Keys);
    }

    [Fact]
    public void Probe_ComputedPower_RequiresSameIndexedVoltage()
    {
        // curr1 with only in0 present: no same-indexed rail → no computed power.
        using var fixture = new SysFsFixture();
        WriteChip(fixture, "hwmon0", "nct6775",
            ("in0_input", "12000"),
            ("curr1_input", "2000"));

        var section = Probe(fixture);

        Assert.Single(section.Sources);
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, section.Sources[0].Status);
        Assert.Empty(section.Sources[0].Keys);
    }

    [Fact]
    public void Probe_DirectPowerBlocksComputedPairingOnSameChannel()
    {
        // The value-SURVIVAL half of the rule (review N4): a non-negative power1_input
        // joins directPowerChannels → the computed power1 twin is blocked (direct key only).
        using var fixture = new SysFsFixture();
        WriteChip(fixture, "hwmon0", "nct6775",
            ("power1_input", "5000000"),
            ("in1_input", "12000"),
            ("curr1_input", "2000"));

        var section = Probe(fixture);

        Assert.Single(section.Sources);
        Assert.Equal(["motherboard-0.power1"], section.Sources[0].Keys); // direct only — computed power1 blocked
    }

    [Fact]
    public void Probe_GlitchedDirectPower_FallsThroughToComputedPairing()
    {
        // Collector fidelity (the VALUE-CONDITIONAL directPowerChannels rule, #45 —
        // review N4): a negative power1_input is a glitch — the channel does NOT join
        // directPowerChannels, so in1 × curr1 still pairs and the collector publishes
        // the computed power1. Status stays key-based (Readable: the machine WOULD
        // publish a key); the detail carries the full truth — the glitched direct file
        // counts as a problem input, the readable key is marked V×I computed.
        using var fixture = new SysFsFixture();
        WriteChip(fixture, "hwmon0", "nct6775",
            ("power1_input", "-5"),
            ("in1_input", "12000"),
            ("curr1_input", "2000"));

        var section = Probe(fixture);

        var source = Assert.Single(section.Sources);
        Assert.Equal(DiagnoseSourceStatus.Readable, source.Status);
        Assert.Equal(["motherboard-0.power1"], source.Keys);
        Assert.Contains("1 power sensor(s) readable (1 computed via V×I)", source.Detail);
        Assert.Contains("1 input(s) missing/unreadable/negative", source.Detail);
    }

    [Fact]
    public void Probe_UnparseableDirectPower_FallsThroughToComputedPairing()
    {
        // Same value-conditional rule for the unparseable case (review N4): "garbage"
        // yields no value → the channel never joins directPowerChannels → the rails
        // still pair and the computed power1 is published.
        using var fixture = new SysFsFixture();
        WriteChip(fixture, "hwmon0", "nct6775",
            ("power1_input", "garbage"),
            ("in1_input", "12000"),
            ("curr1_input", "2000"));

        var section = Probe(fixture);

        var source = Assert.Single(section.Sources);
        Assert.Equal(DiagnoseSourceStatus.Readable, source.Status);
        Assert.Equal(["motherboard-0.power1"], source.Keys);
        Assert.Contains("1 power sensor(s) readable (1 computed via V×I)", source.Detail);
        Assert.Contains("1 input(s) missing/unreadable/negative", source.Detail);
    }

    [Fact]
    public void Probe_UnreadableDirectPower_FallsThroughToComputedPairing()
    {
        // The permissions/IO case (review N4): power1_input is LISTED but cannot be
        // read — a directory stands in for the file (SysFsReader degrades a failed
        // read to null, exactly like an EACCES read on real sysfs; ListDirectory
        // reports directory entries too). The channel does not join
        // directPowerChannels → the rails still pair → the computed power1 publishes.
        using var fixture = new SysFsFixture();
        WriteChip(fixture, "hwmon0", "nct6775",
            ("in1_input", "12000"),
            ("curr1_input", "2000"));
        Directory.CreateDirectory(Path.Combine(fixture.RootPath, "class/hwmon/hwmon0/power1_input"));

        var section = Probe(fixture);

        var source = Assert.Single(section.Sources);
        Assert.Equal(DiagnoseSourceStatus.Readable, source.Status);
        Assert.Equal(["motherboard-0.power1"], source.Keys);
        Assert.Contains("1 power sensor(s) readable (1 computed via V×I)", source.Detail);
        Assert.Contains("1 input(s) missing/unreadable/negative", source.Detail);
    }

    [Fact]
    public void Probe_NegativePower_IsAGlitch()
    {
        using var fixture = new SysFsFixture();
        WriteChip(fixture, "hwmon0", "nct6775", ("power1_input", "-100"));

        var section = Probe(fixture);

        Assert.Single(section.Sources);
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, section.Sources[0].Status);
        Assert.Contains("missing/unreadable/negative", section.Sources[0].Detail);
    }

    [Fact]
    public void Probe_UnreadablePowerInput_IsReportedNotSkippedSilently()
    {
        using var fixture = new SysFsFixture();
        WriteChip(fixture, "hwmon0", "nct6775",
            ("power1_input", "garbage"),
            ("power2_input", "7000000"));

        var section = Probe(fixture);

        Assert.Single(section.Sources);
        Assert.Equal(DiagnoseSourceStatus.Readable, section.Sources[0].Status);
        Assert.Equal(["motherboard-0.power2"], section.Sources[0].Keys);
        Assert.Contains("1 input(s) missing/unreadable/negative", section.Sources[0].Detail);
    }

    [Fact]
    public void Probe_PerGroupIndices_CountContributorsPerGroup()
    {
        using var fixture = new SysFsFixture();
        WriteChip(fixture, "hwmon0", "coretemp", ("temp1_input", "45000"));  // temp-only device — post-#45 temp files confer nothing (no slot, no line)
        WriteChip(fixture, "hwmon1", "nct6775", ("power1_input", "1000000")); // motherboard contributor 0
        WriteChip(fixture, "hwmon2", "nvme0", ("power1_input", "2000000"));   // storage contributor 0
        WriteChip(fixture, "hwmon3", "nct6779d", ("power1_input", "3000000")); // motherboard contributor 1
        WriteChip(fixture, "hwmon4", "nvme1", ("power1_input", "4000000"));   // storage contributor 1

        var section = Probe(fixture);

        var byName = section.Sources.ToDictionary(source => source.Name, StringComparer.Ordinal);
        Assert.Equal(["motherboard-0.power1"], byName["hwmon1 (nct6775)"].Keys);
        Assert.Equal(["motherboard-1.power1"], byName["hwmon3 (nct6779d)"].Keys);
        Assert.Equal(["storage-0.power1"], byName["hwmon2 (nvme0)"].Keys);
        Assert.Equal(["storage-1.power1"], byName["hwmon4 (nvme1)"].Keys);
        Assert.DoesNotContain(byName.Keys, name => name.Contains("coretemp"));
    }

    [Fact]
    public void Probe_TemperatureOnlyDevice_OccupiesNoIndexPostCut()
    {
        // Post-ticket-#45 (power-only cut): temp* files are no longer sensor inputs — they
        // fall through like labels/alarms — so an acpitz thermal zone (temperature-only)
        // contributes nothing and occupies no power-group index (the collector's class
        // remarks state this explicitly). The power device's key is motherboard-0.
        using var fixture = new SysFsFixture();
        WriteChip(fixture, "hwmon0", "acpitz", ("temp1_input", "45000"));
        WriteChip(fixture, "hwmon1", "nct6775", ("power1_input", "12500000"));

        var section = Probe(fixture);

        var source = Assert.Single(section.Sources); // the acpitz zone is not a power source — no line of its own
        Assert.Equal("hwmon1 (nct6775)", source.Name);
        Assert.Equal(["motherboard-0.power1"], source.Keys); // the acpitz zone occupies no slot post-#45
    }

    [Fact]
    public void Probe_NvmeTemperatureOnlyDevice_OccupiesNoIndexPostCut()
    {
        // Same rule for the storage group post-#45: an nvme chip's temperature files are no
        // longer sensor inputs — the temperature-only drive contributes nothing, so the
        // power-exposing drive's key is storage-0.
        using var fixture = new SysFsFixture();
        WriteChip(fixture, "hwmon0", "nvme0", ("temp1_input", "45000"));
        WriteChip(fixture, "hwmon1", "nvme1", ("power1_input", "5000000"));

        var section = Probe(fixture);

        var source = Assert.Single(section.Sources);
        Assert.Equal(["storage-0.power1"], source.Keys);
    }

    [Fact]
    public void Probe_VoltageOnlyDevice_OccupiesAPowerGroupIndexSlot()
    {
        // The VOLTAGE FLIP (ticket #45): in* files ARE power-related post-cut (they feed the
        // computed V × I pairing), so a voltage-only device occupies a power-group index —
        // the opposite of the pre-cut rule (in* went to the cross-component Voltages group,
        // never the power group). It yields no keys of its own (no power/curr files).
        using var fixture = new SysFsFixture();
        WriteChip(fixture, "hwmon0", "nct6775", ("in1_input", "12000"));
        WriteChip(fixture, "hwmon1", "nct6779d", ("power1_input", "3000000"));

        var section = Probe(fixture);

        var source = Assert.Single(section.Sources); // the voltage-only device has no power inputs — no line
        Assert.Equal("hwmon1 (nct6779d)", source.Name);
        Assert.Equal(["motherboard-1.power1"], source.Keys); // the voltage-only device took slot 0
    }

    [Fact]
    public void Probe_GpuOwnedChips_AreOwnedByTheGpuSection()
    {
        using var fixture = new SysFsFixture();
        WriteChip(fixture, "hwmon0", "amdgpu", ("power1_average", "15000000"));
        WriteChip(fixture, "hwmon1", "nvidia", ("power1_input", "25000000"));

        var section = Probe(fixture);

        Assert.Empty(section.Sources); // GPU chips produce no hwmon source lines
        Assert.Contains("GPU chips (hwmon0 (amdgpu), hwmon1 (nvidia)) are owned by the GPU section", section.Verdict);
    }

    [Fact]
    public void Probe_NouveauWithPowerInputs_IsTheKnownGap()
    {
        using var fixture = new SysFsFixture();
        WriteChip(fixture, "hwmon0", "nouveau", ("power1_input", "9000000"));

        var section = Probe(fixture);

        Assert.Single(section.Sources);
        Assert.Equal("hwmon0 (nouveau)", section.Sources[0].Name);
        Assert.Equal(DiagnoseSourceStatus.PresentNotCollected, section.Sources[0].Status);
        Assert.Contains("#32", section.Sources[0].Detail);
        Assert.Empty(section.Sources[0].Keys);
    }

    [Fact]
    public void Probe_NouveauWithoutPowerInputs_IsSilent()
    {
        using var fixture = new SysFsFixture();
        WriteChip(fixture, "hwmon0", "nouveau", ("temp1_input", "50000"));

        var section = Probe(fixture);

        Assert.Empty(section.Sources); // no power-relevant inputs → nothing missed → no gap line
    }

    [Fact]
    public void Probe_DeviceWithoutChipName_IsSkippedAndCounted()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/power1_input", "1000000"); // no name file
        WriteChip(fixture, "hwmon1", "nct6775", ("power1_input", "2000000"));

        var section = Probe(fixture);

        Assert.Single(section.Sources);
        Assert.Equal(["motherboard-0.power1"], section.Sources[0].Keys); // the nameless device does not shift indices
        Assert.Contains("1 skipped without a chip name", section.Verdict);
    }

    [Fact]
    public void Probe_LeadingZeroChannels_AreRejected()
    {
        using var fixture = new SysFsFixture();
        WriteChip(fixture, "hwmon0", "nct6775", ("power01_input", "1000000")); // "01" ≠ "1" — not a valid channel

        var section = Probe(fixture);

        Assert.Empty(section.Sources);
        Assert.Contains("0 expose power-related inputs", section.Verdict);
    }

    [Fact]
    public void Probe_CurrOnlyDevice_ContributesButYieldsNoKeys()
    {
        // A curr input makes the device a power-group contributor (index slot!) but without
        // an in/ power pair it yields no key — the collector's membership-by-exposure rule.
        using var fixture = new SysFsFixture();
        WriteChip(fixture, "hwmon0", "nct6775", ("curr1_input", "2000"));
        WriteChip(fixture, "hwmon1", "nct6779d", ("power1_input", "3000000"));

        var section = Probe(fixture);

        var byName = section.Sources.ToDictionary(source => source.Name, StringComparer.Ordinal);
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, byName["hwmon0 (nct6775)"].Status);
        Assert.Equal(["motherboard-1.power1"], byName["hwmon1 (nct6779d)"].Keys); // index 1 — hwmon0 occupies 0
    }
}
