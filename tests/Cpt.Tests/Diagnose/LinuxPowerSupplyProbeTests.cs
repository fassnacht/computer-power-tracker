using Cpt.Host.Diagnose;
using Cpt.Tests.Collectors.Linux;

namespace Cpt.Tests.Diagnose;

/// <summary>
/// Power-supply (battery) presence section (ticket #46 — informational): the sysfs
/// "type" file convention (Battery vs Mains/USB), the missing-class verdict and the
/// not-collected reporting.
/// </summary>
public class LinuxPowerSupplyProbeTests
{
    private static DiagnoseSection Probe(SysFsFixture fixture) =>
        new LinuxPowerSupplyProbe(fixture.Reader).ProbeAsync().GetAwaiter().GetResult();

    [Fact]
    public void Probe_NoPowerSupplyClass_VerdictExplains()
    {
        using var fixture = new SysFsFixture();

        var section = Probe(fixture);

        Assert.Equal("Battery / power supply (informational)", section.Title);
        Assert.Contains("not found", section.Verdict);
        Assert.Empty(section.Sources);
    }

    [Fact]
    public void Probe_EmptyClass_SaysNoBatteryDevice()
    {
        using var fixture = new SysFsFixture();
        Directory.CreateDirectory(Path.Combine(fixture.RootPath, "class", "power_supply"));

        var section = Probe(fixture);

        Assert.Contains("no battery device", section.Verdict);
        Assert.Empty(section.Sources);
    }

    [Fact]
    public void Probe_BatteryDevice_IsPresentNotCollected()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/power_supply/BAT0/type", "Battery");
        fixture.WriteFile("class/power_supply/BAT0/charge_now", "54321");
        fixture.WriteFile("class/power_supply/AC/type", "Mains"); // adapter — ignored
        fixture.WriteFile("class/power_supply/ACAD/type", "USB Power Delivery"); // ignored

        var section = Probe(fixture);

        var source = Assert.Single(section.Sources);
        Assert.Equal("BAT0", source.Name);
        Assert.Equal(DiagnoseSourceStatus.PresentNotCollected, source.Status);
        Assert.Contains("informational only", source.Detail);
        Assert.Contains("1 battery device(s) present", section.Verdict);
    }

    [Fact]
    public void Probe_MultipleBatteries_ListedInSortedOrder()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/power_supply/BAT1/type", "Battery");
        fixture.WriteFile("class/power_supply/BAT0/type", "Battery");

        var section = Probe(fixture);

        var source = Assert.Single(section.Sources);
        Assert.Equal("BAT0, BAT1", source.Name); // ordinal-sorted enumeration
    }
}
