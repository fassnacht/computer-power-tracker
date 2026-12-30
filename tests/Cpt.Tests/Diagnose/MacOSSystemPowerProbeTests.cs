using Cpt.Host.Diagnose;
using Cpt.Tests.Collectors.Linux;
using Cpt.Tests.Collectors.macOS;

namespace Cpt.Tests.Diagnose;

/// <summary>
/// macOS whole-system power probe (ticket #111 — the diagnose mirror of
/// <c>SystemPowerCollector</c>, #118) against a fake process runner (never a real ioreg):
/// the fact report (AppleSmartBattery presence, adapter state, battery-fact and
/// PowerTelemetryData readability, CycleCount as the informational fact), the source
/// selection (wall input vs battery discharge vs neither — the collector's state machine)
/// and the #53 validation state of the chosen reading (the consistency-check numbers —
/// #118's live validation made permanently visible). The dumps come from the COLLECTOR
/// suite's shared fixture builder (<see cref="SystemPowerCollectorTests.IRegDump"/>) —
/// both sides are tested against the SAME shapes; the macOS rows of
/// <see cref="MirrorContractTests"/> drift-guard the key agreement.
/// </summary>
public class MacOSSystemPowerProbeTests
{
    // ---- Helpers ----

    private static async Task<(DiagnoseSection Section, FakeProcessRunner Runner)> ProbeAsync(string? stdout)
    {
        var runner = new FakeProcessRunner(stdout);
        var section = await new MacOSSystemPowerProbe(runner).ProbeAsync();
        return (section, runner);
    }

    private static DiagnoseSource Source(DiagnoseSection section, string name) =>
        section.Sources.Single(source => source.Name == name);

    // ---- Degradation: the tool and the node ----

    [Fact]
    public async Task ProbeAsync_IRegUnavailable_VerdictOnlySection()
    {
        var (section, runner) = await ProbeAsync(stdout: null); // null = the run failed / tool missing

        Assert.Empty(section.Sources);
        Assert.Contains("could not be read", section.Verdict);
        Assert.Contains("system-0.system_power", section.Verdict);
        Assert.Contains("unavailable", section.Verdict);
        Assert.Single(runner.Calls); // one run attempted — then the graceful verdict
    }

    [Fact]
    public async Task ProbeAsync_NoBatteryNode_VerdictOnlySection()
    {
        // A desktop Mac: the dump parses, but carries no AppleSmartBattery node — the #118
        // sensor has nothing to read. Reported as what it is, never as a defect.
        var (section, _) = await ProbeAsync(SystemPowerCollectorTests.IRegDump(includeBatteryNode: false));

        Assert.Empty(section.Sources);
        Assert.Contains("no AppleSmartBattery node", section.Verdict);
        Assert.Contains("desktop Mac", section.Verdict);
        Assert.Contains("unavailable", section.Verdict);
    }

    // ---- The AC branch: wall input (the collector's state machine, row "On AC") ----

    [Fact]
    public async Task ProbeAsync_OnACCharged_WallInputSelected_KeysAndConsistencyNumbers()
    {
        // The real-machine shape: on AC, charged, SystemPowerIn 2695 mW with a consistent
        // V × I pair (20030 mV × 134 mA = 2684.02 mW — deviation 10.98 mW ≈ 0.41%,
        // tolerance max(10% = 269.5, floor 50) = 269.5 mW → passed).
        var (section, runner) = await ProbeAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "Yes",
            isCharging: "No",
            voltage: "12345",
            instantAmperage: "0",
            cycleCount: "42",
            systemPowerIn: "2695",
            systemVoltageIn: "20030",
            systemCurrentIn: "134"));

        // The invocation mirrors the collector's: one ioreg run, same arguments.
        var call = Assert.Single(runner.Calls);
        Assert.Equal("ioreg", call.FileName);
        Assert.Equal(["-rn", "AppleSmartBattery"], call.Arguments);

        // Fact line 1: the adapter/power state.
        var powerState = Source(section, "power state");
        Assert.Equal(DiagnoseSourceStatus.Readable, powerState.Status);
        Assert.Contains("on AC power (ExternalConnected = Yes)", powerState.Detail);
        Assert.Contains("not charging (IsCharging = No)", powerState.Detail);

        // Fact line 2: the battery facts (all three readable here).
        var batteryFacts = Source(section, "battery facts");
        Assert.Equal(DiagnoseSourceStatus.Readable, batteryFacts.Status);
        Assert.Contains("Voltage 12345 mV", batteryFacts.Detail);
        Assert.Contains("InstantAmperage 0 mA", batteryFacts.Detail);
        Assert.Contains("CycleCount 42", batteryFacts.Detail);

        // Fact line 3: the telemetry block.
        var telemetry = Source(section, "PowerTelemetryData");
        Assert.Equal(DiagnoseSourceStatus.Readable, telemetry.Status);
        Assert.Contains("SystemPowerIn 2695 mW", telemetry.Detail);
        Assert.Contains("SystemVoltageIn 20030 mV", telemetry.Detail);
        Assert.Contains("SystemCurrentIn 134 mA", telemetry.Detail);

        // The selection: wall input — readable, with the collector's key and the #53 numbers.
        var wallInput = Source(section, "wall input");
        Assert.Equal(DiagnoseSourceStatus.Readable, wallInput.Status);
        Assert.Equal(["system-0.system_power"], wallInput.Keys); // the literal pin — SensorKeys scheme
        Assert.Contains("selected (on AC)", wallInput.Detail);
        Assert.Contains("2695 mW → 2.695 W", wallInput.Detail);
        Assert.Contains("consistency check passed", wallInput.Detail);
        Assert.Contains("2684.02 mW", wallInput.Detail);  // SystemVoltageIn × SystemCurrentIn
        Assert.Contains("deviation 10.98 mW, 0.41%", wallInput.Detail);
        Assert.Contains("tolerance 269.5 mW", wallInput.Detail);

        Assert.Equal(4, section.Sources.Count);
        Assert.Contains("on AC power", section.Verdict);
        Assert.Contains("selected source: wall input", section.Verdict);
        Assert.Contains("validation passed — system-0.system_power would be published", section.Verdict);
    }

    [Fact]
    public async Task ProbeAsync_OnACCharging_WallInputStillSelected_ChargingCaveatReported()
    {
        // IsCharging is selection-NEUTRAL (#118): charging or not, the AC sub-state takes
        // the wall input — the difference is the caveat (the reading includes the charging
        // power), which the report carries.
        var (section, _) = await ProbeAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "Yes",
            isCharging: "Yes",
            systemPowerIn: "80000",
            systemVoltageIn: "20500",
            systemCurrentIn: "3900")); // 20.5 V × 3.9 A = 79.95 W ≈ 80 W — within tolerance

        Assert.Contains("charging (IsCharging = Yes)", Source(section, "power state").Detail);

        var wallInput = Source(section, "wall input");
        Assert.Equal(DiagnoseSourceStatus.Readable, wallInput.Status);
        Assert.Equal(["system-0.system_power"], wallInput.Keys);
        Assert.Contains("INCLUDES the charging power", wallInput.Detail); // the caveat, verbatim #118
    }

    [Fact]
    public async Task ProbeAsync_IsChargingUnreadable_StillReportsTheState()
    {
        // IsCharging missing never blocks the state report (selection-neutral fact).
        var (section, _) = await ProbeAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "Yes",
            isCharging: null,
            systemPowerIn: "2695",
            systemVoltageIn: "20030",
            systemCurrentIn: "134"));

        var powerState = Source(section, "power state");
        Assert.Equal(DiagnoseSourceStatus.Readable, powerState.Status);
        Assert.Contains("IsCharging is not readable (selection-neutral", powerState.Detail);
        Assert.Equal(DiagnoseSourceStatus.Readable, Source(section, "wall input").Status);
    }

    [Fact]
    public async Task ProbeAsync_TelemetryBlockMissing_WallInputDegrades()
    {
        // The version-volatile layout: no block at all → the wall-input source cannot
        // deliver; the report says exactly that, per line — never fabricates.
        var (section, _) = await ProbeAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "Yes",
            includeTelemetryBlock: false));

        var telemetry = Source(section, "PowerTelemetryData");
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, telemetry.Status);
        Assert.Contains("not exposed", telemetry.Detail);
        Assert.Contains("version-volatile", telemetry.Detail);

        var wallInput = Source(section, "wall input");
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, wallInput.Status);
        Assert.Contains("SystemPowerIn is not readable", wallInput.Detail);
        Assert.Empty(wallInput.Keys);

        Assert.All(section.Sources, source => Assert.Empty(source.Keys)); // no keys anywhere
        Assert.Contains("validation failed", section.Verdict);
        Assert.Contains("never fabricated", section.Verdict);
    }

    [Fact]
    public async Task ProbeAsync_ConsistencyCheckFailed_ReportsTheNumbers()
    {
        // SystemPowerIn 10000 mW vs SystemVoltageIn × SystemCurrentIn = 20000 mV × 100 mA
        // = 2000 mW — deviation 8000 mW > tolerance max(10% = 1000, 50) = 1000 mW → the
        // reading is not trusted (#53: no inputs survive, no trust).
        var (section, _) = await ProbeAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "Yes",
            systemPowerIn: "10000",
            systemVoltageIn: "20000",
            systemCurrentIn: "100"));

        var wallInput = Source(section, "wall input");
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, wallInput.Status);
        Assert.Empty(wallInput.Keys);
        Assert.Contains("consistency check FAILED", wallInput.Detail);
        Assert.Contains("2000 mW vs SystemPowerIn = 10000 mW", wallInput.Detail);
        Assert.Contains("deviation 8000 mW, 80%", wallInput.Detail);
        Assert.Contains("tolerance 1000 mW", wallInput.Detail);

        Assert.Contains("validation failed", section.Verdict);
    }

    [Fact]
    public async Task ProbeAsync_ConsistencyInputsMissing_NoInputsNoTrust()
    {
        // The #53 mandatory-inputs rule: SystemVoltageIn missing → the check cannot run →
        // the SystemPowerIn reading is not trusted even though it parses.
        var (section, _) = await ProbeAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "Yes",
            systemPowerIn: "2695",
            systemVoltageIn: null,
            systemCurrentIn: "134"));

        var wallInput = Source(section, "wall input");
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, wallInput.Status);
        Assert.Contains("no inputs, no trust", wallInput.Detail);
        Assert.Empty(wallInput.Keys);

        // The telemetry line reports WHICH field is missing.
        Assert.Contains("SystemVoltageIn not readable", Source(section, "PowerTelemetryData").Detail);
    }

    [Theory]
    [InlineData("-5")]      // negative — power draw cannot be negative (#45)
    [InlineData("400000")]  // beyond the 300 W whole-system bound (an mW value read as W)
    public async Task ProbeAsync_SystemPowerInImplausible_Degrades(string systemPowerIn)
    {
        var (section, _) = await ProbeAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "Yes",
            systemPowerIn: systemPowerIn,
            systemVoltageIn: "20030",
            systemCurrentIn: "134"));

        var wallInput = Source(section, "wall input");
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, wallInput.Status);
        Assert.Contains("implausible", wallInput.Detail);
        Assert.Empty(wallInput.Keys);
    }

    [Fact]
    public async Task ProbeAsync_SystemVoltageInZero_ConsistencyInputsIncoherent()
    {
        // The collector's coherence rule: SystemVoltageIn <= 0 → the check cannot run.
        var (section, _) = await ProbeAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "Yes",
            systemPowerIn: "2695",
            systemVoltageIn: "0",
            systemCurrentIn: "134"));

        var wallInput = Source(section, "wall input");
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, wallInput.Status);
        Assert.Contains("missing or incoherent", wallInput.Detail);
        Assert.Contains("no inputs, no trust", wallInput.Detail);
    }

    // ---- The battery branch: discharge (the collector's state machine, row "On battery") ----

    [Fact]
    public async Task ProbeAsync_OnBatteryDischarging_BatteryDischargeSelected_WithComputedWatts()
    {
        // Voltage 12000 mV × InstantAmperage -3000 mA = 36 W (the amperage is negative
        // while discharging; the product is negated — the collector's computation).
        var (section, _) = await ProbeAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "No",
            voltage: "12000",
            instantAmperage: "-3000",
            cycleCount: "100",
            includeTelemetryBlock: false));

        Assert.Contains("on battery (ExternalConnected = No)", Source(section, "power state").Detail);

        var discharge = Source(section, "battery discharge");
        Assert.Equal(DiagnoseSourceStatus.Readable, discharge.Status);
        Assert.Equal(["system-0.system_power"], discharge.Keys);
        Assert.Contains("36 W", discharge.Detail);
        Assert.Contains("band checks passed", discharge.Detail);

        // The telemetry line reports its absence honestly — the battery selection ignores it.
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, Source(section, "PowerTelemetryData").Status);

        Assert.Contains("on battery", section.Verdict);
        Assert.Contains("selected source: battery discharge", section.Verdict);
        Assert.Contains("validation passed", section.Verdict);
    }

    [Theory]
    [InlineData(null)]   // missing entirely
    [InlineData("0")]    // zero — a battery-powered machine always DRAWS current
    [InlineData("5000")] // positive — contradicts the state
    public async Task ProbeAsync_OnBatteryAmperageNotNegative_Incoherent(string? instantAmperage)
    {
        var (section, _) = await ProbeAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "No",
            voltage: "12000",
            instantAmperage: instantAmperage));

        var discharge = Source(section, "battery discharge");
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, discharge.Status);
        Assert.Contains("missing or not negative", discharge.Detail);
        Assert.Contains("always draws current", discharge.Detail); // the incoherence reason
        Assert.Empty(discharge.Keys);
        Assert.Contains("validation failed", section.Verdict);
    }

    [Fact]
    public async Task ProbeAsync_OnBatteryAmperageBeyondBand_Degrades()
    {
        var (section, _) = await ProbeAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "No",
            voltage: "12000",
            instantAmperage: "-25000")); // beyond the 20 A discharge band

        var discharge = Source(section, "battery discharge");
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, discharge.Status);
        Assert.Contains("exceeds the 20000 mA discharge band", discharge.Detail);
        Assert.Empty(discharge.Keys);
    }

    [Fact]
    public async Task ProbeAsync_OnBatteryVoltageMissing_Degrades()
    {
        var (section, _) = await ProbeAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "No",
            voltage: null,
            instantAmperage: "-3000"));

        var discharge = Source(section, "battery discharge");
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, discharge.Status);
        Assert.Contains("Voltage is missing", discharge.Detail);
        Assert.Empty(discharge.Keys);
    }

    [Fact]
    public async Task ProbeAsync_OnBatteryVoltageOutsideBand_Degrades()
    {
        var (section, _) = await ProbeAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "No",
            voltage: "1000", // below the 3 V battery floor
            instantAmperage: "-3000"));

        var discharge = Source(section, "battery discharge");
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, discharge.Status);
        Assert.Contains("battery band", discharge.Detail);
        Assert.Empty(discharge.Keys);
    }

    // ---- The state machine's anchor: unreadable ExternalConnected ----

    [Theory]
    [InlineData(null)]    // the fact is missing
    [InlineData("0")]     // an integer shape — the parser only accepts Yes/No
    [InlineData("maybe")] // garbage — never guessed (#53)
    public async Task ProbeAsync_ExternalConnectedUnreadable_NoSourceSelectable(string? externalConnected)
    {
        var (section, _) = await ProbeAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: externalConnected,
            voltage: "12000",
            instantAmperage: "-3000",
            systemPowerIn: "2695",
            systemVoltageIn: "20030",
            systemCurrentIn: "134"));

        var powerState = Source(section, "power state");
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, powerState.Status);
        Assert.Contains("never guessed", powerState.Detail);

        // No selection line at all — the power-state line carries the why.
        Assert.Equal(3, section.Sources.Count);
        Assert.All(section.Sources, source => Assert.Empty(source.Keys));
        Assert.Contains("no source selectable", section.Verdict);
        Assert.Contains("never guessed", section.Verdict);
    }

    // ---- Parsing defenses (the collector's narrow-parse posture, mirrored) ----

    [Fact]
    public async Task ProbeAsync_MalformedValues_ReportedNotReadable()
    {
        // Garbage where integers belong → "not readable (missing or unparseable)" per fact
        // — never a guessed value.
        var (section, _) = await ProbeAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "Yes",
            voltage: "garbage",
            instantAmperage: "-3000",
            systemPowerIn: "abc",
            systemVoltageIn: "20030",
            systemCurrentIn: "134"));

        var batteryFacts = Source(section, "battery facts");
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, batteryFacts.Status);
        Assert.Contains("Voltage not readable (missing or unparseable)", batteryFacts.Detail);

        var telemetry = Source(section, "PowerTelemetryData");
        Assert.Equal(DiagnoseSourceStatus.PresentNotReadable, telemetry.Status);
        Assert.Contains("SystemPowerIn not readable", telemetry.Detail);

        Assert.Contains("SystemPowerIn is not readable", Source(section, "wall input").Detail);
    }

    [Fact]
    public async Task ProbeAsync_NestedLookAlikes_NeverLeak()
    {
        // The fixture ALWAYS carries the nested ChargerData IsCharging (0/1 integer,
        // unspaced) and — with includeChildNode — a child instance's InstantAmperage.
        // Neither may reach the top-level facts (the collector's parsing defenses).
        var (onAC, _) = await ProbeAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "Yes",
            isCharging: null, // top-level IsCharging absent — ChargerData's look-alike must NOT fill it
            systemPowerIn: "2695",
            systemVoltageIn: "20030",
            systemCurrentIn: "134"));
        Assert.Contains("IsCharging is not readable", Source(onAC, "power state").Detail);

        var (onBattery, _) = await ProbeAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "No",
            voltage: "12000",
            instantAmperage: null, // absent — the child's -9999 must NOT fill it
            includeChildNode: true));
        Assert.Contains("InstantAmperage not readable", Source(onBattery, "battery facts").Detail);
        Assert.Contains("missing or not negative", Source(onBattery, "battery discharge").Detail);
    }

    [Fact]
    public async Task ProbeAsync_SpacedTelemetryPairs_StillParsed()
    {
        // The real shape is the inline "Key"=Value pair; the fixture's spacing knob
        // ("Key" = Value) pins the parser's defensive leniency (the collector's test
        // suite pins the same shape — the probe mirrors it).
        var (section, _) = await ProbeAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "Yes",
            systemPowerIn: "2695",
            systemVoltageIn: "20030",
            systemCurrentIn: "134",
            telemetrySpacing: " "));

        Assert.Equal(DiagnoseSourceStatus.Readable, Source(section, "PowerTelemetryData").Status);
        Assert.Equal(DiagnoseSourceStatus.Readable, Source(section, "wall input").Status);
        Assert.Equal(["system-0.system_power"], Source(section, "wall input").Keys);
    }

    [Fact]
    public async Task ProbeAsync_CycleCountAbsent_InformationalOnly()
    {
        // CycleCount not exposed by this machine/firmware — reported as unreadable, but
        // it never drives the battery-facts status (the collector does not read it).
        var (section, _) = await ProbeAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "Yes",
            voltage: "12345",
            instantAmperage: "0",
            cycleCount: null,
            systemPowerIn: "2695",
            systemVoltageIn: "20030",
            systemCurrentIn: "134"));

        var batteryFacts = Source(section, "battery facts");
        Assert.Equal(DiagnoseSourceStatus.Readable, batteryFacts.Status); // Voltage + InstantAmperage readable
        Assert.Contains("CycleCount not readable (informational — the collector does not read it)", batteryFacts.Detail);
    }

    // ---- Contract plumbing ----

    [Fact]
    public async Task ProbeAsync_CanceledToken_Propagates()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var runner = new FakeProcessRunner(string.Empty);
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => new MacOSSystemPowerProbe(runner).ProbeAsync(cts.Token));

        Assert.Empty(runner.Calls); // cancellation precedes the tool run — shutdown is not a probe failure
    }

    [Fact]
    public void Constructor_NullProcessRunner_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new MacOSSystemPowerProbe(null!));
    }
}
