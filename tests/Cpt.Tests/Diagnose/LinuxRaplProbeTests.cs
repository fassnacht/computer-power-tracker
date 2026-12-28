using Cpt.Host.Diagnose;
using Cpt.Tests.Collectors.Linux;

namespace Cpt.Tests.Diagnose;

/// <summary>
/// RAPL (powercap) probe (ticket #46): zone discovery in both sysfs layouts, per-zone
/// exists/readable/why-not verdicts, the cpu-N.package_power dry-run keys (index scheme +
/// stability mirrors RaplCollector) and the sub-domain "not collected, by design" lines.
/// Fixtures with ':' in zone names (the real RAPL layout) use <see cref="ColonNameFactAttribute"/>.
/// </summary>
public class LinuxRaplProbeTests
{
    private static LinuxRaplProbe CreateProbe(SysFsFixture fixture) => new(fixture.Reader);

    private static DiagnoseSection Probe(SysFsFixture fixture) =>
        CreateProbe(fixture).ProbeAsync().GetAwaiter().GetResult();

    [Fact]
    public void Probe_NoPowerCapClass_VerdictExplains()
    {
        using var fixture = new SysFsFixture();

        var section = Probe(fixture);

        Assert.Equal("CPU package power (RAPL / powercap)", section.Title);
        Assert.Contains("not found", section.Verdict);
        Assert.Contains("VMs/containers", section.Verdict);
        Assert.Empty(section.Sources);
    }

    [ColonNameFact]
    public void Probe_FlatLayout_ReadablePackages_YieldPackagePowerKeys()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/powercap/intel-rapl:0/energy_uj", "123456789");
        fixture.WriteFile("class/powercap/intel-rapl:1/energy_uj", "987654321");

        var section = Probe(fixture);

        Assert.Equal(2, section.Sources.Count);
        Assert.Equal("intel-rapl:0", section.Sources[0].Name);
        Assert.Equal(DiagnoseSourceStatus.Readable, section.Sources[0].Status);
        Assert.Equal(["cpu-0.package_power"], section.Sources[0].Keys);
        Assert.Equal("intel-rapl:1", section.Sources[1].Name);
        Assert.Equal(["cpu-1.package_power"], section.Sources[1].Keys);
        Assert.Contains("2 package domain(s)", section.Verdict);
        Assert.Contains("2 package domain(s) readable", section.Verdict);
    }

    [ColonNameFact]
    public void Probe_NestedLayout_PackageDomainsAndSubDomains()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/powercap/intel-rapl/intel-rapl:0/energy_uj", "111");
        fixture.WriteFile("class/powercap/intel-rapl/intel-rapl:0:1/energy_uj", "222");

        var section = Probe(fixture);

        Assert.Equal(2, section.Sources.Count);
        Assert.Equal("intel-rapl:0", section.Sources[0].Name);
        Assert.Equal(DiagnoseSourceStatus.Readable, section.Sources[0].Status);
        Assert.Equal(["cpu-0.package_power"], section.Sources[0].Keys);
        Assert.Equal("intel-rapl:0:1", section.Sources[1].Name);
        Assert.Equal(DiagnoseSourceStatus.PresentNotCollected, section.Sources[1].Status);
        Assert.Contains("double-count", section.Sources[1].Detail);
        Assert.Contains("1 package domain(s), 1 sub-domain(s)", section.Verdict);
    }

    [ColonNameFact]
    public void Probe_AmdRapLZone_IsRecognized()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/powercap/amd_rapl:0/energy_uj", "555");

        var section = Probe(fixture);

        Assert.Single(section.Sources);
        Assert.Equal("amd_rapl:0", section.Sources[0].Name);
        Assert.Equal(["cpu-0.package_power"], section.Sources[0].Keys);
    }

    [ColonNameFact]
    public void Probe_UnreadableEnergyCounter_KeepsItsIndexSlot()
    {
        // Collector fidelity: an existing-but-garbage counter keeps the domain's index slot
        // (RaplCollector skips the READ but the sorted domain list still occupies the index),
        // so the readable neighbors keep their keys.
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/powercap/intel-rapl:0/energy_uj", "100");
        fixture.WriteFile("class/powercap/intel-rapl:1/energy_uj", "not-a-number");
        fixture.WriteFile("class/powercap/intel-rapl:2/energy_uj", "300");

        var section = Probe(fixture);

        Assert.Equal(3, section.Sources.Count);
        Assert.Equal(["cpu-0.package_power"], section.Sources[0].Keys);
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, section.Sources[1].Status);
        Assert.Contains("not a number", section.Sources[1].Detail);
        Assert.Empty(section.Sources[1].Keys);
        Assert.Equal(["cpu-2.package_power"], section.Sources[2].Keys);
        Assert.Contains("3 package domain(s), 0 sub-domain(s); 2 package domain(s) readable", section.Verdict);
    }

    [UnixOnlyFact]
    public void Probe_ExistingButUnreadableCounter_ReportsPermissions()
    {
        // chmod 000 → File.Exists true, File.ReadAllText UnauthorizedAccessException →
        // SysFsReader degrades to null → "exists but unreadable" (the permissions branch).
        // The attribute skips this test on Windows; the IsWindows guard below additionally
        // satisfies the platform-compatibility analyzer (CA1416) for SetUnixFileMode.
        using var fixture = new SysFsFixture();
        var energyPath = Path.Combine(fixture.RootPath, "class", "powercap", "intel-rapl:0", "energy_uj");
        Directory.CreateDirectory(Path.GetDirectoryName(energyPath)!);
        File.WriteAllText(energyPath, "12345");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(energyPath, UnixFileMode.None);
        }

        try
        {
            var section = Probe(fixture);

            Assert.Single(section.Sources);
            Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, section.Sources[0].Status);
            Assert.Contains("unreadable", section.Sources[0].Detail);
            Assert.Contains("permissions", section.Sources[0].Detail);
            Assert.Empty(section.Sources[0].Keys);
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(energyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }

    [ColonNameFact]
    public void Probe_ZoneWithoutEnergyCounter_IsNotCollectible()
    {
        using var fixture = new SysFsFixture();
        Directory.CreateDirectory(Path.Combine(fixture.RootPath, "class", "powercap", "intel-rapl:0"));

        var section = Probe(fixture);

        Assert.Single(section.Sources);
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, section.Sources[0].Status);
        Assert.Contains("energy_uj", section.Sources[0].Detail);
        Assert.Contains("not a permissions issue", section.Sources[0].Detail); // N1: the detail carries the full truth (no read attempted)
    }

    [Fact]
    public void Probe_NonRapLEntries_AreIgnored()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/powercap/some-other-zone/energy_uj", "1");
        fixture.WriteFile("class/powercap/intel_rapl_0/energy_uj", "2"); // wrong prefix (underscore between intel and rapl) — colon-free on purpose: ':' is an NT stream separator (SysFsFixture's Windows limitation), and only the prefix rule is at stake here

        var section = Probe(fixture);

        Assert.Empty(section.Sources);
        Assert.Contains("0 RAPL zone(s)", section.Verdict);
    }
}
