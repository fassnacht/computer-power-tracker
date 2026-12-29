using Cpt.Host.Diagnose;

namespace Cpt.Tests.Diagnose;

/// <summary>
/// Battery probes (ticket #46 — informational): the pure flag mapping of the production
/// P/Invoke wrapper (unit-testable on every OS — no API call) and the section assembly of
/// the fake-seam wrapper (present/absent/unknown/unavailable → report model). The real
/// <see cref="WindowsBatteryStatusProbe.Probe"/> is only exercised for its "never throws,
/// valid outcome" contract (it gates on Windows and degrades everywhere else).
/// </summary>
public class WindowsBatteryProbeTests
{
    // ---- pure mapping (WindowsBatteryStatusProbe.MapStatus) ----

    [Fact]
    public void MapStatus_NoBatteryFlag_IsAbsent()
    {
        var status = WindowsBatteryStatusProbe.MapStatus(acLineStatus: 1, batteryFlag: 0x80, batteryPercent: 255);

        Assert.Equal(BatteryProbeOutcome.Absent, status.Outcome);
        Assert.Null(status.Detail);
    }

    [Fact]
    public void MapStatus_UnknownFlag_WinsOverTheNoBatteryBit()
    {
        // 0xFF (unknown) has the 0x80 bit set — the unknown check must come first.
        var status = WindowsBatteryStatusProbe.MapStatus(acLineStatus: 1, batteryFlag: 0xFF, batteryPercent: 255);

        Assert.Equal(BatteryProbeOutcome.Unknown, status.Outcome);
    }

    [Fact]
    public void MapStatus_ChargingOnAc_CombinesDetailParts()
    {
        var status = WindowsBatteryStatusProbe.MapStatus(acLineStatus: 1, batteryFlag: 0x08, batteryPercent: 87);

        Assert.Equal(BatteryProbeOutcome.Present, status.Outcome);
        Assert.Equal("charging, 87% charge, on AC power", status.Detail);
    }

    [Fact]
    public void MapStatus_OnBattery_UnknownPercent()
    {
        var status = WindowsBatteryStatusProbe.MapStatus(acLineStatus: 0, batteryFlag: 0x00, batteryPercent: 255);

        Assert.Equal(BatteryProbeOutcome.Present, status.Outcome);
        Assert.Equal("charge unknown, on battery", status.Detail);
    }

    [Fact]
    public void MapStatus_UnknownLinePower_ReportsIt()
    {
        var status = WindowsBatteryStatusProbe.MapStatus(acLineStatus: 255, batteryFlag: 0x00, batteryPercent: 50);

        Assert.Equal(BatteryProbeOutcome.Present, status.Outcome);
        Assert.Equal("50% charge, line power status unknown", status.Detail);
    }

    [Fact]
    public void MapStatus_NoFlagsAndNoPercent_YieldsNoDetail()
    {
        var status = WindowsBatteryStatusProbe.MapStatus(acLineStatus: 7, batteryFlag: 0x00, batteryPercent: 200);

        Assert.Equal(BatteryProbeOutcome.Present, status.Outcome);
        Assert.Null(status.Detail); // nothing recognizable to report
    }

    // ---- production wrapper contract (any OS) ----

    [UnixOnlyFact]
    public void Probe_OffWindows_ReportsUnavailableWithoutThrowing()
    {
        var status = new WindowsBatteryStatusProbe().Probe();

        Assert.Equal(BatteryProbeOutcome.Unavailable, status.Outcome);
        Assert.Contains("Windows-only", status.Detail);
    }

    [Fact]
    public void Probe_NeverThrows_AndYieldsAValidOutcome()
    {
        // On Windows CI this calls the real API (a battery-less runner VM reports absent);
        // anywhere else the gate short-circuits. Either way: a valid outcome, no exception.
        var status = new WindowsBatteryStatusProbe().Probe();

        Assert.True(Enum.IsDefined(status.Outcome));
    }

    // ---- section assembly (fake seam) ----

    [Theory]
    [InlineData(BatteryProbeOutcome.Present, "charging, 87%, on AC power", DiagnoseSourceStatus.PresentNotCollected)]
    [InlineData(BatteryProbeOutcome.Absent, null, DiagnoseSourceStatus.Absent)]
    [InlineData(BatteryProbeOutcome.Unknown, "the API call failed", DiagnoseSourceStatus.Unavailable)]
    [InlineData(BatteryProbeOutcome.Unavailable, "Windows-only", DiagnoseSourceStatus.Unavailable)]
    public async Task Probe_SectionMapsOutcome(BatteryProbeOutcome outcome, string? detail, DiagnoseSourceStatus expected)
    {
        var probe = new WindowsBatteryProbe(new FakeBatteryStatusProbe(new BatteryStatus(outcome, detail)));

        var section = await probe.ProbeAsync();

        Assert.Equal("Battery (informational)", section.Title);
        var source = Assert.Single(section.Sources);
        Assert.Equal("battery", source.Name);
        Assert.Equal(expected, source.Status);
        if (outcome == BatteryProbeOutcome.Present)
        {
            Assert.Contains("charging, 87%, on AC power", source.Detail);
            Assert.Contains("#36", source.Detail); // the WMI system-info fallback (ticket #36) is referenced, not invented
        }
    }

    [Fact]
    public async Task Probe_Present_VerdictSaysInformationalOnly()
    {
        var probe = new WindowsBatteryProbe(new FakeBatteryStatusProbe(new BatteryStatus(BatteryProbeOutcome.Present, "87% charge")));

        var section = await probe.ProbeAsync();

        Assert.Contains("informational only", section.Verdict);
        Assert.Contains("does not collect battery sensors", section.Verdict);
    }
}
