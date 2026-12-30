using Cpt.Collectors.macOS;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.Tests.Collectors.Linux;
using Microsoft.Extensions.Logging;

namespace Cpt.Tests.Collectors.macOS;

/// <summary>
/// macOS whole-system power collector (ticket #118) against a fake process runner (never a
/// real ioreg, never real hardware): the source-selection state machine (on battery →
/// battery discharge V × A; on AC → wall input SystemPowerIn; the charging caveat is
/// documentation, not a source switch), the #53 mitigations for the SystemPowerIn source
/// the #12 spike had rejected (internal consistency check SystemVoltageIn ×
/// SystemCurrentIn ≈ SystemPowerIn, range plausibility bounds, narrow defensive parsing —
/// nested/child look-alikes never leak in), the graceful-degradation policy (no plausible
/// value → no sensor, never fabricated; debug-once per condition), the level-1 component
/// toggle (level-1-first: no ioreg run when the group is off) and the invocation contract.
/// </summary>
public class SystemPowerCollectorTests
{
    // ---- Fixture builder (the real ioreg plist-ish format, trimmed to the facts) ----
    //
    // Top-level properties print "Key" = Value (whitespace around '='); nested dictionary
    // entries print "Key"=Value (NO whitespace) — the fixture carries both shapes on
    // purpose (ChargerData's IsCharging look-alike) to pin the parser's defense. The
    // child-node section carries an InstantAmperage look-alike that must NEVER leak into
    // the facts (the scan stops at the first child node).

    private const string RootNodeLine =
        "+-o AppleSmartBattery  <class AppleSmartBattery, id 0x10000084d, registered, matched, active, busy 0 (6 ms), retain 10>";

    /// <summary>
    /// Builds an <c>ioreg -rn AppleSmartBattery</c> dump from the given facts. A <c>null</c>
    /// parameter omits the property line entirely (the fact is unreadable);
    /// <paramref name="includeTelemetryBlock"/> = false omits the whole PowerTelemetryData
    /// line. The noise fields (accumulators, a u64-range value, BatteryPower) are always
    /// present — the parser must pick ONLY the trusted fields.
    /// <para>
    /// Shared with the diagnose suite (ticket #111): <see cref="Cpt.Tests.Diagnose.MacOSSystemPowerProbeTests"/>
    /// and the macOS rows of <see cref="Cpt.Tests.Diagnose.MirrorContractTests"/> build their
    /// dumps through this builder (internal, same assembly) — the #118 collector and the #111
    /// probe are tested against the SAME fixture shapes. <paramref name="cycleCount"/> is
    /// diagnose-only (the collector never parses it — #118 scope); <paramref name="includeBatteryNode"/> = false
    /// models a dump WITHOUT the AppleSmartBattery node (a desktop Mac — the parser's
    /// node-absent path).
    /// </para>
    /// </summary>
    internal static string IRegDump(
        string? externalConnected = null,
        string? isCharging = null,
        string? voltage = null,
        string? instantAmperage = null,
        string? systemPowerIn = null,
        string? systemVoltageIn = null,
        string? systemCurrentIn = null,
        bool includeTelemetryBlock = true,
        bool includeChildNode = true,
        string telemetrySpacing = "",
        string? cycleCount = null,
        bool includeBatteryNode = true)
    {
        if (!includeBatteryNode)
        {
            // A dump WITHOUT the battery node (desktop Mac): an unrelated node stands in —
            // the parsers anchor on "<class AppleSmartBattery," and must find nothing.
            return string.Join("\n",
            [
                "+-o AppleACPIPlatformExpert  <class AppleACPIPlatformExpert, id 0x1, registered, matched, active, busy 0 (1 ms), retain 10>",
                "  | {",
                "  |   \"IOClass\" = \"AppleACPIPlatformExpert\"",
                "  | }",
            ]) + "\n";
        }

        var lines = new List<string>
        {
            RootNodeLine,
            "  | {",
            "  |   \"TimeRemaining\" = 65535",
        };

        if (externalConnected is not null)
        {
            lines.Add($"  |   \"ExternalConnected\" = {externalConnected}");
        }

        if (voltage is not null)
        {
            lines.Add($"  |   \"Voltage\" = {voltage}");
        }

        if (isCharging is not null)
        {
            lines.Add($"  |   \"IsCharging\" = {isCharging}");
        }

        if (cycleCount is not null)
        {
            lines.Add($"  |   \"CycleCount\" = {cycleCount}");
        }

        if (includeTelemetryBlock)
        {
            // Inline-dictionary pairs: "Key"=Value (the real shape; the fixture's spacing
            // knob inserts spaces around '=' to pin the parser's defensive leniency).
            var pairs = new List<string>
            {
                // Noise: accumulator + u64-range value + BatteryPower — never the source.
                $"\"AccumulatedWallEnergyEstimate\"{telemetrySpacing}={telemetrySpacing}461598332",
                $"\"AdapterEfficiencyLoss\"{telemetrySpacing}={telemetrySpacing}18446744073709551539",
            };
            if (systemPowerIn is not null)
            {
                pairs.Add($"\"SystemPowerIn\"{telemetrySpacing}={telemetrySpacing}{systemPowerIn}");
            }

            if (systemVoltageIn is not null)
            {
                pairs.Add($"\"SystemVoltageIn\"{telemetrySpacing}={telemetrySpacing}{systemVoltageIn}");
            }

            if (systemCurrentIn is not null)
            {
                pairs.Add($"\"SystemCurrentIn\"{telemetrySpacing}={telemetrySpacing}{systemCurrentIn}");
            }

            pairs.Add($"\"BatteryPower\"{telemetrySpacing}={telemetrySpacing}0");
            lines.Add($"  |   \"PowerTelemetryData\" = {{ {string.Join(",", pairs)} }}");
        }

        if (instantAmperage is not null)
        {
            lines.Add($"  |   \"InstantAmperage\" = {instantAmperage}");
        }

        // The nested look-alike: ChargerData carries its OWN IsCharging (0/1 integer,
        // unspaced) — the top-level scan must never pick it up.
        lines.Add("  |   \"ChargerData\" = {\"NotChargingReason\"=4194305,\"IsCharging\"=0}");
        lines.Add("  |   \"FullyCharged\" = Yes");
        lines.Add("  | }");
        lines.Add("  | ");

        if (includeChildNode)
        {
            // The child look-alike: a DIFFERENT instance's InstantAmperage — the scan
            // stops at the first child node, so it must never leak into the facts.
            lines.Add("  +-o AppleSmartBatteryPack  <class AppleSmartBatteryPack, id 0x100000857, registered, matched, active, busy 0 (5 ms), retain 9>");
            lines.Add("  |   \"InstantAmperage\" = -9999");
            lines.Add("  | }");
        }

        return string.Join("\n", lines) + "\n";
    }

    private static (SystemPowerCollector Collector, CapturingLogger<SystemPowerCollector> Logger, FakeProcessRunner Runner) Create(
        string? stdout = null,
        CollectorOptions? options = null)
    {
        var logger = new CapturingLogger<SystemPowerCollector>();
        var runner = new FakeProcessRunner(stdout);
        var collector = new SystemPowerCollector(logger, options ?? new CollectorOptions(), runner);
        return (collector, logger, runner);
    }

    private static IReadOnlyList<(LogLevel Level, string Message)> DebugEntries(CapturingLogger<SystemPowerCollector> logger) =>
        logger.Entries.Where(entry => entry.Level == LogLevel.Debug).ToList();

    private static CollectorOptions WithSystemDisabled()
    {
        var options = new CollectorOptions();
        options.Components[ComponentGroup.System.ToKey()] = new ComponentToggleOptions { Enabled = false };
        return options;
    }

    // ---- The AC branch: wall input (the ticket's table, row "On AC" / "On AC, charging") ----

    [Fact]
    public async Task ReadAsync_OnAC_EmitsWallInputSensor_MilliwattsToWatts_StableContract()
    {
        // The real-hardware capture of the #12 target machine (AC, full charge, idle):
        // SystemPowerIn 5519 mW → 5.519 W; the consistency check passes (0.35% skew).
        var (collector, logger, _) = Create(IRegDump(
            externalConnected: "Yes",
            isCharging: "No",
            systemPowerIn: "5519",
            systemVoltageIn: "20521",
            systemCurrentIn: "268"));

        var sensors = await collector.ReadAsync();

        var sensor = Assert.Single(sensors);
        Assert.Equal("system-0.system_power", sensor.Key); // one machine: index always 0
        Assert.Equal(ComponentGroup.System, sensor.Component);
        Assert.Equal(SensorType.Power, sensor.Type);
        Assert.Equal(SensorKind.Hardware, sensor.Kind); // a direct reading — the #88 taxonomy is unchanged
        Assert.Equal(5.519, sensor.Value, precision: 9); // mW → W
        Assert.Equal("W", sensor.Unit);
        Assert.Equal("System Power", sensor.Name);
        Assert.Empty(logger.Entries); // the happy path is silent (debug-once is for degradation only)
    }

    [Fact]
    public async Task ReadAsync_OnACCharging_StillWallInput_IsChargingIsSelectionNeutral()
    {
        // The ticket's charging caveat: while charging, the wall input INCLUDES the
        // charging power — but it still DELIVERS, and IsCharging does not switch the
        // source (both AC sub-states select the wall input; the caveat is documentation).
        var (collector, _, _) = Create(IRegDump(
            externalConnected: "Yes",
            isCharging: "Yes",
            systemPowerIn: "80000",
            systemVoltageIn: "20500",
            systemCurrentIn: "3900")); // 20.5 V × 3.9 A = 79.95 W ≈ 80 W — within tolerance

        var sensors = await collector.ReadAsync();

        var sensor = Assert.Single(sensors);
        Assert.Equal(80.0, sensor.Value, precision: 9);
    }

    [Fact]
    public async Task ReadAsync_OnAC_ZeroWallReading_IsPublished()
    {
        // A 0 W wall reading is published like anywhere else (legitimate idle; the #78
        // plausibility guard is a downstream concern) — CONSISTENT facts (0 × 20.5 V ≈ 0).
        // (The battery branch's zero amperage is a DIFFERENT case: a state incoherence —
        // see ReadAsync_OnBattery_ZeroAmperage_Degrades_NeverEmitsZero.)
        var (collector, logger, _) = Create(IRegDump(
            externalConnected: "Yes",
            systemPowerIn: "0",
            systemVoltageIn: "20521",
            systemCurrentIn: "0"));

        var sensors = await collector.ReadAsync();

        var sensor = Assert.Single(sensors);
        Assert.Equal(0.0, sensor.Value);
        Assert.Empty(logger.Entries);
    }

    // ---- The battery branch: discharge (the ticket's table, row "On battery") ----

    [Fact]
    public async Task ReadAsync_OnBattery_EmitsDischargeSensor_VoltageTimesAmperage()
    {
        // 12706 mV × -2500 mA = -31.765 W → the discharge draw is +31.765 W (the
        // amperage is negative while discharging; the product is negated). The wall
        // telemetry is absent on this fixture — the battery branch does not need it.
        var (collector, logger, _) = Create(IRegDump(
            externalConnected: "No",
            voltage: "12706",
            instantAmperage: "-2500",
            includeTelemetryBlock: false));

        var sensors = await collector.ReadAsync();

        var sensor = Assert.Single(sensors);
        Assert.Equal("system-0.system_power", sensor.Key);
        Assert.Equal(ComponentGroup.System, sensor.Component);
        Assert.Equal(31.765, sensor.Value, precision: 9);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task ReadAsync_OnBattery_ZeroAmperage_Degrades_NeverEmitsZero()
    {
        // A machine reporting battery power (ExternalConnected = No) ALWAYS draws current
        // — a zero amperage contradicts the state (a just-unplugged transition window, a
        // stale fact) → no sensor, never a misleading 0 W (#53). Debug-once across cycles.
        var (collector, logger, _) = Create(IRegDump(
            externalConnected: "No",
            voltage: "12706",
            instantAmperage: "0"));

        Assert.Empty(await collector.ReadAsync());
        Assert.Empty(await collector.ReadAsync()); // second cycle: deduped

        var debug = DebugEntries(logger);
        var entry = Assert.Single(debug);
        Assert.Contains("InstantAmperage", entry.Message, StringComparison.Ordinal);
        Assert.Contains("incoherent", entry.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadAsync_OnBattery_PositiveAmperage_Degrades()
    {
        // A charging-direction current on battery contradicts ExternalConnected = No —
        // the same incoherence defense (it would be charging power, not load).
        var (collector, logger, _) = Create(IRegDump(
            externalConnected: "No",
            voltage: "12706",
            instantAmperage: "1500"));

        Assert.Empty(await collector.ReadAsync());
        Assert.Single(DebugEntries(logger));
    }

    [Fact]
    public async Task ReadAsync_OnBattery_MissingAmperage_Degrades()
    {
        var (collector, logger, _) = Create(IRegDump(
            externalConnected: "No",
            voltage: "12706",
            instantAmperage: null));

        Assert.Empty(await collector.ReadAsync());
        Assert.Single(DebugEntries(logger));
    }

    [Fact]
    public async Task ReadAsync_OnBattery_ChildNodeLookAlike_NeverLeaksIntoTheFacts()
    {
        // The fixture's child node carries InstantAmperage = -9999 — a DIFFERENT
        // instance's property. The scan stops at the first child node: the parent's
        // missing amperage must degrade, never compute with the child's value.
        var (collector, logger, _) = Create(IRegDump(
            externalConnected: "No",
            voltage: "12706",
            instantAmperage: null,
            includeChildNode: true));

        Assert.Empty(await collector.ReadAsync());
        Assert.Single(DebugEntries(logger)); // battery-not-discharging — NOT a 127 W sensor
    }

    [Theory]
    [InlineData("0")]       // below the band
    [InlineData("50000")]   // above the band (3–30 V)
    public async Task ReadAsync_OnBattery_VoltageOutOfRange_Degrades(string voltage)
    {
        var (collector, logger, _) = Create(IRegDump(
            externalConnected: "No",
            voltage: voltage,
            instantAmperage: "-2500"));

        Assert.Empty(await collector.ReadAsync());
        var entry = Assert.Single(DebugEntries(logger));
        Assert.Contains("band", entry.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadAsync_OnBattery_CurrentBeyondBand_Degrades()
    {
        // |−25000| mA exceeds the 20 A discharge band — a glitch fact.
        var (collector, logger, _) = Create(IRegDump(
            externalConnected: "No",
            voltage: "12706",
            instantAmperage: "-25000"));

        Assert.Empty(await collector.ReadAsync());
        var entry = Assert.Single(DebugEntries(logger));
        Assert.Contains("discharge band", entry.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadAsync_OnBattery_DischargeBeyondWholeSystemBound_Degrades()
    {
        // Facts individually in-band (25 V, 20 A) but the computed draw (500 W) exceeds
        // the 300 W whole-system bound — an incoherent combination, degraded.
        var (collector, logger, _) = Create(IRegDump(
            externalConnected: "No",
            voltage: "25000",
            instantAmperage: "-20000"));

        Assert.Empty(await collector.ReadAsync());
        var entry = Assert.Single(DebugEntries(logger));
        Assert.Contains("300", entry.Message, StringComparison.Ordinal);
    }

    // ---- The #53 mitigations for SystemPowerIn (the source the #12 spike rejected) ----

    [Fact]
    public async Task ReadAsync_OnAC_ConsistencyCheck_PassesWithinTolerance_RealSpikeNumbers()
    {
        // The #12 spike's capture: SystemPowerIn 2466 mW, SystemVoltageIn 20543 mV,
        // SystemCurrentIn 120 mA → product 2465.16 mW (0.03% skew) — WITHIN tolerance.
        var (collector, logger, _) = Create(IRegDump(
            externalConnected: "Yes",
            systemPowerIn: "2466",
            systemVoltageIn: "20543",
            systemCurrentIn: "120"));

        var sensors = await collector.ReadAsync();

        var sensor = Assert.Single(sensors);
        Assert.Equal(2.466, sensor.Value, precision: 9);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task ReadAsync_OnAC_ConsistencyFails_Rejected_NeverTrusted()
    {
        // THE #53 mitigation's headline case: SystemPowerIn 5519 mW but the wall
        // voltage × current says 20521 mV × 100 mA = 2052.1 mW — a factor ~2.7 off, far
        // beyond the tolerance → the reading is NOT trusted → no sensor, debug-once.
        var (collector, logger, _) = Create(IRegDump(
            externalConnected: "Yes",
            systemPowerIn: "5519",
            systemVoltageIn: "20521",
            systemCurrentIn: "100"));

        Assert.Empty(await collector.ReadAsync());
        var entry = Assert.Single(DebugEntries(logger));
        Assert.Contains("consistency", entry.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("2052.1", entry.Message, StringComparison.Ordinal); // the product, for diagnosis
    }

    [Fact]
    public async Task ReadAsync_OnAC_ConsistencyInputsMissing_CheckCannotRun_ReadingNotTrusted()
    {
        // The check's inputs are MANDATORY: without SystemVoltageIn/SystemCurrentIn the
        // consistency check cannot run — and an unvalidated reading from the source the
        // spike rejected is exactly what #118 conditioned on validation.
        var (collector, logger, _) = Create(IRegDump(
            externalConnected: "Yes",
            systemPowerIn: "5519",
            systemVoltageIn: null,
            systemCurrentIn: null));

        Assert.Empty(await collector.ReadAsync());
        var entry = Assert.Single(DebugEntries(logger));
        Assert.Contains("consistency check cannot run", entry.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadAsync_OnAC_NegativeSystemPowerIn_Skipped_NeverGuessed()
    {
        // The ValidatePower pattern (#53): power draw cannot be negative (#45) — a
        // negative reading is a glitch, skipped once, never zero-filled.
        var (collector, logger, _) = Create(IRegDump(
            externalConnected: "Yes",
            systemPowerIn: "-500",
            systemVoltageIn: "20521",
            systemCurrentIn: "268"));

        Assert.Empty(await collector.ReadAsync());
        var entry = Assert.Single(DebugEntries(logger));
        Assert.Contains("negative", entry.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadAsync_OnAC_ImplausibleSystemPowerIn_Skipped_BeyondBound()
    {
        // The unit-confusion glitch class: an mW value read as W (5519 "W" = 5519000 mW)
        // exceeds the 300 W whole-system bound → skipped, debug-once.
        var (collector, logger, _) = Create(IRegDump(
            externalConnected: "Yes",
            systemPowerIn: "5519000",
            systemVoltageIn: "20521",
            systemCurrentIn: "268"));

        Assert.Empty(await collector.ReadAsync());
        var entry = Assert.Single(DebugEntries(logger));
        Assert.Contains("implausible", entry.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadAsync_OnAC_MissingTelemetryBlock_Degrades()
    {
        // No PowerTelemetryData line at all (the block is version-volatile — it may move
        // or change shape): degrade to no sensor, never fabricate.
        var (collector, logger, _) = Create(IRegDump(
            externalConnected: "Yes",
            includeTelemetryBlock: false));

        Assert.Empty(await collector.ReadAsync());
        var entry = Assert.Single(DebugEntries(logger));
        Assert.Contains("unavailable", entry.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadAsync_OnAC_MissingSystemPowerIn_Degrades()
    {
        // The block exists but its SystemPowerIn field does not (the layout is
        // version-volatile — narrow parse, degrade on any parse failure).
        var (collector, logger, _) = Create(IRegDump(
            externalConnected: "Yes",
            systemPowerIn: null,
            systemVoltageIn: "20521",
            systemCurrentIn: "268"));

        Assert.Empty(await collector.ReadAsync());
        Assert.Single(DebugEntries(logger));
    }

    [Fact]
    public async Task ReadAsync_OnAC_TelemetrySpacingVariant_StillParsed_DefensiveLeniency()
    {
        // The trusted fields are integers; the parser accepts the block's pair spacing
        // defensively (the real dump is "Key"=Value unspaced — a version that spacing-
        // variants still parses the SAME fields, and nothing else).
        var (collector, _, _) = Create(IRegDump(
            externalConnected: "Yes",
            systemPowerIn: "5519",
            systemVoltageIn: "20521",
            systemCurrentIn: "268",
            telemetrySpacing: " "));

        var sensors = await collector.ReadAsync();

        var sensor = Assert.Single(sensors);
        Assert.Equal(5.519, sensor.Value, precision: 9);
    }

    [Fact]
    public async Task ReadAsync_NestedLookAlike_IsChargingInChargerData_NeverOverwritesTheTopLevelFact()
    {
        // ChargerData carries "IsCharging"=0 (nested, unspaced, integer) — the top-level
        // scan requires the spaced "Key" = Value shape, so the look-alike never becomes a
        // top-level fact. IsCharging is selection-neutral anyway; the sensor flows.
        var (collector, _, _) = Create(IRegDump(
            externalConnected: "Yes",
            isCharging: "Yes",
            systemPowerIn: "5519",
            systemVoltageIn: "20521",
            systemCurrentIn: "268"));

        var sensors = await collector.ReadAsync();

        Assert.Single(sensors);
    }

    // ---- State unreadable: the degradation floor ----

    [Fact]
    public async Task ReadAsync_ExternalConnectedMissing_UnknownState_NoSensor()
    {
        // The state machine's anchor fact is unreadable: neither source can be selected —
        // degrade, never guess (#53).
        var (collector, logger, _) = Create(IRegDump(
            externalConnected: null,
            systemPowerIn: "5519",
            systemVoltageIn: "20521",
            systemCurrentIn: "268"));

        Assert.Empty(await collector.ReadAsync());
        var entry = Assert.Single(DebugEntries(logger));
        Assert.Contains("ExternalConnected", entry.Message, StringComparison.Ordinal);
        Assert.Contains("never guessed", entry.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")] // an empty dump (no matching node)
    [InlineData("+-o IOPlatformExpertDevice  <class IOPlatformExpertDevice, id 0x1, registered, matched, active, busy 0 (0 ms), retain 1>\n  |   \"board-id\" = \"Mac-J137APX\"\n")]
    public async Task ReadAsync_NoBatteryNode_UnknownState_NoSensor(string dump)
    {
        // A machine without an AppleSmartBattery node (a desktop Mac): all facts unreadable
        // → the unknown-state degradation.
        var (collector, logger, _) = Create(dump);

        Assert.Empty(await collector.ReadAsync());
        Assert.Single(DebugEntries(logger));
    }

    [Fact]
    public async Task ReadAsync_InvalidBoolValues_Unreadable_NotGuessed()
    {
        // ExternalConnected carrying something that is not Yes/No (0/1 integers, garbage):
        // unreadable — never guessed into a state.
        var (collector, logger, _) = Create(IRegDump(externalConnected: "0"));

        Assert.Empty(await collector.ReadAsync());
        Assert.Single(DebugEntries(logger));
    }

    // ---- Degradation policy + invocation contract ----

    [Fact]
    public async Task ReadAsync_IoregUnavailable_DebugOnce_NoSensors()
    {
        // The runner returns null for missing/broken/failed/timed-out runs alike — the
        // gpu:nvidia-unavailable pattern: one Debug line per process, zero sensors.
        var (collector, logger, _) = Create(stdout: null);

        Assert.Empty(await collector.ReadAsync());
        Assert.Empty(await collector.ReadAsync());

        var debug = DebugEntries(logger);
        var entry = Assert.Single(debug);
        Assert.Contains("ioreg", entry.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadAsync_ToggleOff_NoIoregRun_NoDiagnostics()
    {
        // Level-1-first (the PowerMetricsCollector pattern): with the system group
        // disabled there is nothing to collect — the tool is never run and no
        // diagnostics are emitted (a disabled group is a decision).
        var runner = new FakeProcessRunner(IRegDump(externalConnected: "Yes", systemPowerIn: "5519", systemVoltageIn: "20521", systemCurrentIn: "268"));
        var logger = new CapturingLogger<SystemPowerCollector>();
        var collector = new SystemPowerCollector(logger, WithSystemDisabled(), runner);

        Assert.Empty(await collector.ReadAsync());

        Assert.Empty(runner.Calls);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task ReadAsync_InvokesIoreg_WithExpectedArguments_OneRunPerCycle()
    {
        var runner = new FakeProcessRunner(IRegDump(externalConnected: "Yes", systemPowerIn: "5519", systemVoltageIn: "20521", systemCurrentIn: "268"));
        var logger = new CapturingLogger<SystemPowerCollector>();
        var collector = new SystemPowerCollector(logger, new CollectorOptions(), runner);

        await collector.ReadAsync();
        await collector.ReadAsync();

        Assert.Equal(2, runner.Calls.Count); // one run per cycle (the power state changes — no memo)
        foreach (var call in runner.Calls)
        {
            Assert.Equal("ioreg", call.FileName);
            Assert.Equal(new[] { "-rn", "AppleSmartBattery" }, call.Arguments);
            Assert.Equal(TimeSpan.FromSeconds(10), call.Timeout);
        }
    }

    [Fact]
    public async Task ReadAsync_CanceledToken_Propagates()
    {
        // Shutdown is not a failure (the IProcessRunner contract): cancellation propagates
        // like everywhere else in the sampling pipeline — BEFORE anything is touched: the
        // tool is never spawned for a cancelled cycle.
        var runner = new FakeProcessRunner(IRegDump(externalConnected: "Yes"));
        var collector = new SystemPowerCollector(new CapturingLogger<SystemPowerCollector>(), new CollectorOptions(), runner);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => collector.ReadAsync(cts.Token));
        Assert.Empty(runner.Calls); // the pre-check short-circuits before the spawn
    }
}
