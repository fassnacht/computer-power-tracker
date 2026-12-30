using System.Globalization;
using Cpt.Collectors.Linux;
using Cpt.Core.Sensors;

namespace Cpt.Host.Diagnose;

/// <summary>
/// macOS whole-system power probe for the diagnose report (ticket #111 — the mirror of the
/// Windows battery probe and the Linux power-supply probe, upgraded by #118's override):
/// reports what <c>SystemPowerCollector</c> (#118) would see and do RIGHT NOW, from the
/// same UNPRIVILEGED <c>ioreg -rn AppleSmartBattery</c> dump (one run, same arguments and
/// timeout as the collector):
/// <list type="bullet">
/// <item><description><b>AppleSmartBattery presence</b> — the battery/PMU node the #118
/// sensor reads (absent on desktop Macs: reported, never guessed).</description></item>
/// <item><description><b>Adapter state</b> — <c>ExternalConnected</c> / <c>IsCharging</c>
/// → which power state the machine is in.</description></item>
/// <item><description><b>Fact readability</b> — <c>Voltage</c> / <c>InstantAmperage</c> /
/// <c>CycleCount</c> (the discharge inputs; CycleCount is informational — the collector
/// does not read it) and the <c>PowerTelemetryData</c> block
/// (<c>SystemPowerIn</c> / <c>SystemVoltageIn</c> / <c>SystemCurrentIn</c>).</description></item>
/// <item><description><b>Source selection</b> — which source the collector would pick this
/// instant (wall input vs battery discharge vs neither) and the #53 validation state of
/// the chosen reading, consistency-check numbers included: this makes #118's live
/// validation of the undocumented PMU telemetry permanently visible in
/// <c>--diagnose</c>.</description></item>
/// </list>
/// <para>
/// <b>Mirroring discipline:</b> the fact parsing and the selection/validation rules are
/// standalone duplicates of <c>SystemPowerCollector</c>'s (the ownership-boundary trade of
/// #46 — probes reuse only public collector seams; the bounds, the consistency tolerance
/// and the narrow parse are re-declared here and drift-guarded by the macOS rows of
/// <c>MirrorContractTests</c>: the keys the collector would publish and the keys this
/// probe's dry run claims must be identical per scenario). The key itself is built through
/// the same <see cref="SensorKeys.Build"/> scheme (one machine → index always 0).
/// </para>
/// <para>
/// <b>Posture (#53 never-fabricate, applied to the report):</b> every fact is reported as
/// what it IS — value + unit when readable, "not readable" with the reason (missing line,
/// unparseable value, absent block) when not. macOS versions and hardware vary (the
/// telemetry layout is version-volatile; desktop Macs have no battery node): the report
/// says what ISN'T there and why, and degrades per section (ioreg failure or a missing
/// node → verdict-only section) instead of inventing facts. The probe runs no sudo and
/// writes nothing — ioreg is read-only, like every diagnose probe.
/// </para>
/// </summary>
public sealed class MacOSSystemPowerProbe : IDiagnoseProbe
{
    // ---- The collector's invocation, duplicated verbatim (ownership boundary; the
    // SystemPowerCollector constants are its canonical source — MirrorContractTests guards
    // the agreement of the RULES below against the collector's behaviour). ----

    private const string IRegExecutable = "ioreg";
    private static readonly IReadOnlyList<string> IRegArguments = ["-rn", "AppleSmartBattery"];
    private static readonly TimeSpan IRegTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The whole-system power bound (W) — mirrors <c>SystemPowerCollector.MaxSystemPowerWatts</c>.</summary>
    private const double MaxSystemPowerWatts = 300.0;

    /// <summary>The same bound in the wall input's reported unit (mW) — mirrors <c>SystemPowerCollector.MaxSystemPowerMilliWatts</c>.</summary>
    private const long MaxSystemPowerMilliWatts = 300_000;

    /// <summary>Battery voltage band, mV — mirrors <c>SystemPowerCollector</c>'s band (3–30 V: every laptop battery pack).</summary>
    private const long MinBatteryVoltageMilliVolts = 3_000;
    private const long MaxBatteryVoltageMilliVolts = 30_000;

    /// <summary>Discharge current magnitude bound, mA — mirrors <c>SystemPowerCollector.MaxDischargeAmperageMilliAmps</c>.</summary>
    private const long MaxDischargeAmperageMilliAmps = 20_000;

    /// <summary>The #53 consistency tolerance — mirrors <c>SystemPowerCollector</c>'s (10% of the reading or a 50 mW floor, whichever is larger).</summary>
    private const double ConsistencyToleranceRelative = 0.10;
    private const double ConsistencyToleranceFloorMilliWatts = 50.0;

    private readonly IProcessRunner _processRunner;

    /// <param name="processRunner">Process seam for ioreg (tests inject a fake; never spawns in unit tests).</param>
    public MacOSSystemPowerProbe(IProcessRunner processRunner)
    {
        ArgumentNullException.ThrowIfNull(processRunner);
        _processRunner = processRunner;
    }

    /// <inheritdoc />
    public string SectionTitle => "Whole-system power (ioreg AppleSmartBattery)";

    /// <inheritdoc />
    public async Task<DiagnoseSection> ProbeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var stdout = await _processRunner
            .RunAsync(IRegExecutable, IRegArguments, IRegTimeout, cancellationToken)
            .ConfigureAwait(false);

        if (stdout is null)
        {
            // The collector's gpu:nvidia-unavailable / systempower:ioreg-unavailable shape:
            // verdict-only section, no sources — the sensor is unavailable this run.
            return new DiagnoseSection(
                SectionTitle,
                "The ioreg dump could not be read (ioreg not available, failed, timed out or exited non-zero) — " +
                "the whole-system power sensor (system-0.system_power, #118) is unavailable on this run.",
                []);
        }

        var facts = ParseFacts(stdout);

        if (!facts.NodeFound)
        {
            // Desktop Macs carry no AppleSmartBattery node — the #118 sensor has nothing to
            // read. Reported as what it is (absent telemetry), never as a defect.
            return new DiagnoseSection(
                SectionTitle,
                "The ioreg dump carries no AppleSmartBattery node — no battery/PMU telemetry on this machine " +
                "(a desktop Mac?): the whole-system power sensor (system-0.system_power, #118) is unavailable.",
                []);
        }

        var sources = new List<DiagnoseSource>(4);
        sources.Add(BuildPowerStateSource(facts));
        sources.Add(BuildBatteryFactsSource(facts));
        sources.Add(BuildTelemetrySource(facts));

        var selection = SelectSource(facts); // what the collector would do right now

        if (selection.Selected)
        {
            sources.Add(selection.Source);
        }

        return new DiagnoseSection(SectionTitle, BuildVerdict(facts, selection), sources);
    }

    // ---- Source line 1: the adapter/power state (the state machine's anchor fact) ----

    private static DiagnoseSource BuildPowerStateSource(IRegFacts facts)
    {
        var chargingPart = facts.IsCharging switch
        {
            true => ", charging (IsCharging = Yes)",
            false => ", not charging (IsCharging = No)",
            // IsCharging is selection-NEUTRAL (#118): both AC sub-states take the wall input
            // — an unreadable IsCharging never blocks the state report.
            null => ". IsCharging is not readable (selection-neutral — both AC sub-states take the wall input)",
        };

        if (facts.ExternalConnected is not { } externalConnected)
        {
            return new DiagnoseSource(
                "power state",
                DiagnoseSourceStatus.PresentNotReadable,
                "the dump carries no readable ExternalConnected fact (missing, or not Yes/No) — the power state " +
                "is unknown; the source is never guessed (#53) and no system-power sensor would be emitted.",
                []);
        }

        var statePart = externalConnected
            ? $"on AC power (ExternalConnected = Yes){chargingPart}"
            : $"on battery (ExternalConnected = No){chargingPart}";

        return new DiagnoseSource(
            "power state",
            DiagnoseSourceStatus.Readable,
            statePart + ".",
            []);
    }

    // ---- Source line 2: the battery facts (the discharge inputs + the informational cycle count) ----

    private static DiagnoseSource BuildBatteryFactsSource(IRegFacts facts)
    {
        var voltagePart = DescribeMilliVolts(facts.VoltageMilliVolts, "Voltage");
        var amperagePart = DescribeMilliAmps(facts.InstantAmperageMilliAmps, "InstantAmperage");
        // CycleCount is informational (the collector does not read it — #118 scope): its
        // absence is reported, but it never drives the line's status.
        var cycleCountPart = facts.CycleCount is { } cycleCount
            ? $"CycleCount {cycleCount.ToString(CultureInfo.InvariantCulture)}"
            : "CycleCount not readable (informational — the collector does not read it)";

        // Status: the collector's discharge inputs (Voltage × InstantAmperage) are the
        // load-bearing facts — both readable → the line is readable; either missing or
        // unparseable → the battery branch would degrade on battery power.
        var readable = facts.VoltageMilliVolts is not null && facts.InstantAmperageMilliAmps is not null;
        var closing = readable
            ? " — the battery discharge inputs are readable."
            : " — the battery discharge inputs are not both readable; the battery branch would degrade on battery power.";

        return new DiagnoseSource(
            "battery facts",
            readable ? DiagnoseSourceStatus.Readable : DiagnoseSourceStatus.PresentNotReadable,
            $"{voltagePart}, {amperagePart}, {cycleCountPart}{closing}",
            []);
    }

    // ---- Source line 3: the PowerTelemetryData block (the wall-input source + #53 inputs) ----

    private static DiagnoseSource BuildTelemetrySource(IRegFacts facts)
    {
        if (facts.TelemetryBlockFound)
        {
            var powerPart = DescribeMilliWatts(facts.SystemPowerInMilliWatts, "SystemPowerIn");
            var voltagePart = DescribeMilliVolts(facts.SystemVoltageInMilliVolts, "SystemVoltageIn");
            var currentPart = DescribeMilliAmps(facts.SystemCurrentInMilliAmps, "SystemCurrentIn");

            var allReadable = facts.SystemPowerInMilliWatts is not null
                && facts.SystemVoltageInMilliVolts is not null
                && facts.SystemCurrentInMilliAmps is not null;

            return new DiagnoseSource(
                "PowerTelemetryData",
                allReadable ? DiagnoseSourceStatus.Readable : DiagnoseSourceStatus.PresentNotReadable,
                $"{powerPart}, {voltagePart}, {currentPart}" + (allReadable
                    ? " — the wall-input source and its #53 consistency-check inputs are all readable."
                    : " — some fields are not readable: the #53 consistency check requires SystemVoltageIn × " +
                      "SystemCurrentIn, and without all three inputs the SystemPowerIn reading is not trusted " +
                      "(no inputs, no trust)."),
                []);
        }

        return new DiagnoseSource(
            "PowerTelemetryData",
            DiagnoseSourceStatus.PresentNotReadable,
            "the PowerTelemetryData block is not exposed (the layout is version-volatile — parse narrowly, never " +
            "fabricate): the wall-input source cannot deliver, so on AC the sensor degrades.",
            []);
    }

    // ---- Source line 4 + the verdict: the source selection and the #53 validation state ----

    /// <summary>
    /// The selection result: <see cref="Selected"/> = the state anchor is readable (a source
    /// was chosen — the selection line exists); <see cref="Source"/> = the chosen source's
    /// line (Readable + the key when the reading passes the collector's validation, else
    /// PresentNotReadable with the reason — the #53 numbers included).
    /// </summary>
    private readonly record struct Selection(bool Selected, DiagnoseSource Source);

    private static Selection SelectSource(IRegFacts facts)
    {
        if (facts.ExternalConnected is not { } externalConnected)
        {
            return new Selection(false, null!); // the power-state line already carries the why
        }

        return externalConnected
            ? SelectWallInput(facts)
            : SelectBatteryDischarge(facts);
    }

    /// <summary>
    /// The AC branch, mirroring <c>SystemPowerCollector.ReadWallInput</c>: the wall input is
    /// selected, then guarded by the #53 mitigations (range plausibility + the mandatory
    /// consistency check). <c>IsCharging</c> is selection-neutral — both AC sub-states take
    /// the wall input; the charging caveat (the reading includes the charging power) is
    /// documented, not a source switch.
    /// </summary>
    private static Selection SelectWallInput(IRegFacts facts)
    {
        const string Name = "wall input";

        if (facts.SystemPowerInMilliWatts is not { } powerMilliWatts)
        {
            return new Selection(true, new DiagnoseSource(
                Name,
                DiagnoseSourceStatus.PresentNotReadable,
                "selected (on AC), but SystemPowerIn is not readable — no sensor this run (see the " +
                "PowerTelemetryData line for which fields are missing).",
                []));
        }

        if (powerMilliWatts < 0 || powerMilliWatts > MaxSystemPowerMilliWatts)
        {
            return new Selection(true, new DiagnoseSource(
                Name,
                DiagnoseSourceStatus.PresentNotReadable,
                $"selected (on AC), but SystemPowerIn = {powerMilliWatts.ToString(CultureInfo.InvariantCulture)} mW " +
                $"is negative or beyond the {MaxSystemPowerMilliWatts.ToString(CultureInfo.InvariantCulture)} mW " +
                "whole-system bound — implausible; no sensor (never fabricated).",
                []));
        }

        // The #53 consistency check: SystemVoltageIn × SystemCurrentIn ≈ SystemPowerIn.
        // The inputs are MANDATORY — no inputs, no check, no trust.
        if (facts.SystemVoltageInMilliVolts is not { } voltageInMilliVolts || voltageInMilliVolts <= 0
            || facts.SystemCurrentInMilliAmps is not { } currentInMilliAmps || currentInMilliAmps < 0)
        {
            return new Selection(true, new DiagnoseSource(
                Name,
                DiagnoseSourceStatus.PresentNotReadable,
                "selected (on AC), but the #53 consistency check cannot run (SystemVoltageIn/SystemCurrentIn " +
                "missing or incoherent) — no inputs, no trust; no sensor this run.",
                []));
        }

        var productMilliWatts = voltageInMilliVolts * (double)currentInMilliAmps / 1000.0; // mV × mA = µW → mW
        var toleranceMilliWatts = Math.Max(
            ConsistencyToleranceRelative * powerMilliWatts,
            ConsistencyToleranceFloorMilliWatts);
        var deviationMilliWatts = Math.Abs(productMilliWatts - powerMilliWatts);

        if (deviationMilliWatts > toleranceMilliWatts)
        {
            return new Selection(true, new DiagnoseSource(
                Name,
                DiagnoseSourceStatus.PresentNotReadable,
                $"selected (on AC), but the #53 consistency check FAILED: SystemVoltageIn × SystemCurrentIn = " +
                $"{productMilliWatts.ToString("0.##", CultureInfo.InvariantCulture)} mW vs SystemPowerIn = " +
                $"{powerMilliWatts.ToString(CultureInfo.InvariantCulture)} mW ({DescribeDeviation(deviationMilliWatts, powerMilliWatts)}; " +
                $"tolerance {toleranceMilliWatts.ToString("0.##", CultureInfo.InvariantCulture)} mW) — the reading is " +
                "not trusted; no sensor this run.",
                []));
        }

        return new Selection(true, new DiagnoseSource(
            Name,
            DiagnoseSourceStatus.Readable,
            $"selected (on AC) — wall input: SystemPowerIn {powerMilliWatts.ToString(CultureInfo.InvariantCulture)} mW → " +
            $"{(powerMilliWatts / 1000.0).ToString("0.###", CultureInfo.InvariantCulture)} W; #53 consistency check passed: " +
            $"SystemVoltageIn × SystemCurrentIn = {productMilliWatts.ToString("0.##", CultureInfo.InvariantCulture)} mW vs " +
            $"{powerMilliWatts.ToString(CultureInfo.InvariantCulture)} mW ({DescribeDeviation(deviationMilliWatts, powerMilliWatts)}; " +
            $"tolerance {toleranceMilliWatts.ToString("0.##", CultureInfo.InvariantCulture)} mW). " +
            "Charging caveat: while the battery charges the reading INCLUDES the charging power — the honest wall draw, " +
            "not the load alone.",
            [SensorKeys.Build(ComponentGroup.System, 0, "system_power")])); // one machine: index always 0 — the collector's rule
    }

    /// <summary>
    /// The battery branch, mirroring <c>SystemPowerCollector.ReadBatteryDischarge</c>: the
    /// discharge (Voltage × InstantAmperage, negated — the amperage is negative while
    /// discharging) is selected on battery power, then guarded by the same bounds. A
    /// zero/positive amperage on battery is state-INCOHERENT (a battery-powered machine
    /// always draws current) and degrades instead of emitting a misleading figure.
    /// </summary>
    private static Selection SelectBatteryDischarge(IRegFacts facts)
    {
        const string Name = "battery discharge";

        if (facts.InstantAmperageMilliAmps is not { } amperageMilliAmps || amperageMilliAmps >= 0)
        {
            return new Selection(true, new DiagnoseSource(
                Name,
                DiagnoseSourceStatus.PresentNotReadable,
                "selected (on battery), but InstantAmperage is missing or not negative — a battery-powered machine " +
                "always draws current, so the facts are incoherent; no sensor this run (never fabricated).",
                []));
        }

        if (amperageMilliAmps < -MaxDischargeAmperageMilliAmps)
        {
            return new Selection(true, new DiagnoseSource(
                Name,
                DiagnoseSourceStatus.PresentNotReadable,
                $"selected (on battery), but InstantAmperage = {amperageMilliAmps.ToString(CultureInfo.InvariantCulture)} mA " +
                $"exceeds the {MaxDischargeAmperageMilliAmps.ToString(CultureInfo.InvariantCulture)} mA discharge band — " +
                "implausible; no sensor this run.",
                []));
        }

        if (facts.VoltageMilliVolts is not { } voltageMilliVolts)
        {
            return new Selection(true, new DiagnoseSource(
                Name,
                DiagnoseSourceStatus.PresentNotReadable,
                "selected (on battery), but Voltage is missing from the dump — no sensor this run (never fabricated).",
                []));
        }

        if (voltageMilliVolts < MinBatteryVoltageMilliVolts || voltageMilliVolts > MaxBatteryVoltageMilliVolts)
        {
            return new Selection(true, new DiagnoseSource(
                Name,
                DiagnoseSourceStatus.PresentNotReadable,
                $"selected (on battery), but Voltage = {voltageMilliVolts.ToString(CultureInfo.InvariantCulture)} mV is " +
                $"outside the {MinBatteryVoltageMilliVolts.ToString(CultureInfo.InvariantCulture)}–" +
                $"{MaxBatteryVoltageMilliVolts.ToString(CultureInfo.InvariantCulture)} mV battery band — implausible; " +
                "no sensor this run.",
                []));
        }

        var watts = -(voltageMilliVolts * (double)amperageMilliAmps) / 1_000_000.0; // µW → W, negated (A < 0)
        if (!double.IsFinite(watts) || watts > MaxSystemPowerWatts)
        {
            return new Selection(true, new DiagnoseSource(
                Name,
                DiagnoseSourceStatus.PresentNotReadable,
                $"selected (on battery), but the computed draw {watts.ToString("0.###", CultureInfo.InvariantCulture)} W " +
                $"is non-finite or beyond the {MaxSystemPowerWatts.ToString("0.###", CultureInfo.InvariantCulture)} W " +
                "whole-system bound — no sensor this run (never fabricated).",
                []));
        }

        return new Selection(true, new DiagnoseSource(
            Name,
            DiagnoseSourceStatus.Readable,
            $"selected (on battery) — battery discharge: Voltage × InstantAmperage = " +
            $"{watts.ToString("0.###", CultureInfo.InvariantCulture)} W (the amperage is negative while discharging; " +
            "band checks passed).",
            [SensorKeys.Build(ComponentGroup.System, 0, "system_power")]));
    }

    // ---- The verdict (the one-line section summary) ----

    private static string BuildVerdict(IRegFacts facts, Selection selection)
    {
        var statePart = facts.ExternalConnected switch
        {
            true => "on AC power",
            false => "on battery",
            null => "power state unreadable",
        };

        if (!selection.Selected)
        {
            return $"AppleSmartBattery present — {statePart}; no source selectable — no sensor this run " +
                "(the state is never guessed, #53).";
        }

        var sourceName = selection.Source.Name;
        var outcome = selection.Source.Status == DiagnoseSourceStatus.Readable
            ? $"validation passed — system-0.system_power would be published"
            : "validation failed — no sensor this run (never fabricated, #53)";

        return $"AppleSmartBattery present — {statePart}; selected source: {sourceName}; {outcome}.";
    }

    // ---- Detail formatting helpers (invariant culture throughout — the suite's rule) ----

    private static string DescribeMilliVolts(long? valueMilliVolts, string name) =>
        valueMilliVolts is { } value
            ? $"{name} {value.ToString(CultureInfo.InvariantCulture)} mV"
            : $"{name} not readable (missing or unparseable)";

    private static string DescribeMilliAmps(long? valueMilliAmps, string name) =>
        valueMilliAmps is { } value
            ? $"{name} {value.ToString(CultureInfo.InvariantCulture)} mA"
            : $"{name} not readable (missing or unparseable)";

    private static string DescribeMilliWatts(long? valueMilliWatts, string name) =>
        valueMilliWatts is { } value
            ? $"{name} {value.ToString(CultureInfo.InvariantCulture)} mW"
            : $"{name} not readable (missing or unparseable)";

    /// <summary>
    /// The deviation descriptor for the consistency-check lines: absolute mW always; the
    /// relative share only when the reading is positive (a 0 mW reading makes the percent
    /// undefined — the floor tolerance carries the check there, never a fabricated ratio).
    /// </summary>
    private static string DescribeDeviation(double deviationMilliWatts, long powerMilliWatts)
    {
        var absolute = $"deviation {deviationMilliWatts.ToString("0.##", CultureInfo.InvariantCulture)} mW";
        return powerMilliWatts > 0
            ? $"{absolute}, {(deviationMilliWatts / powerMilliWatts * 100.0).ToString("0.##", CultureInfo.InvariantCulture)}%"
            : absolute;
    }

    // ---- ioreg parsing (standalone duplicate of SystemPowerCollector's narrow parse —
    // ownership boundary; MirrorContractTests drift-guards the agreement). The dump is
    // ioreg's plist-ish text: the AppleSmartBattery node's top-level properties print as
    //  |   "Key" = Value (whitespace around '='), while nested dictionary entries print
    // INLINE as "Key"=Value (no whitespace) — the whitespace requirement keeps nested
    // look-alikes (ChargerData's IsCharging, BatteryData's BatteryPower) out of the
    // top-level scan. The node's properties print BEFORE its children, so the scan anchors
    // on the node's class line and stops at the first child node ( "+-o " ). ----

    /// <summary>
    /// The facts the probe reports. Every fact is nullable: missing or unparseable =
    /// "not readable" (the report says so per line — never a guessed value). <see cref="NodeFound"/>
    /// answers "AppleSmartBattery present?" independently of the fact readability.
    /// </summary>
    private readonly record struct IRegFacts(
        bool NodeFound,
        bool TelemetryBlockFound,
        bool? ExternalConnected,
        bool? IsCharging,
        long? VoltageMilliVolts,
        long? InstantAmperageMilliAmps,
        long? CycleCount,
        long? SystemPowerInMilliWatts,
        long? SystemVoltageInMilliVolts,
        long? SystemCurrentInMilliAmps);

    private static IRegFacts ParseFacts(string stdout)
    {
        var nodeFound = false;
        var telemetryBlockFound = false;
        bool? externalConnected = null;
        bool? isCharging = null;
        long? voltageMilliVolts = null;
        long? instantAmperageMilliAmps = null;
        long? cycleCount = null;
        string? telemetryBlock = null;

        var inBatteryNode = false;
        foreach (var rawLine in stdout.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');

            if (!inBatteryNode)
            {
                // Anchor on the battery node's own class line — "<class AppleSmartBattery,"
                // (the comma excludes look-alike class names like AppleSmartBatteryPack).
                if (line.Contains("<class AppleSmartBattery,", StringComparison.Ordinal))
                {
                    inBatteryNode = true;
                    nodeFound = true;
                }

                continue;
            }

            if (line.TrimStart().StartsWith("+-o ", StringComparison.Ordinal))
            {
                break; // the first child node — its properties belong to another instance
            }

            if (!TryParseTopLevelProperty(line, out var key, out var value))
            {
                continue;
            }

            switch (key)
            {
                case "ExternalConnected":
                    // Overwrite only on a successful parse: a stray line that does not parse
                    // as Yes/No must never un-set a real fact.
                    if (TryParseBool(value, out var connected))
                    {
                        externalConnected = connected;
                    }

                    break;
                case "IsCharging":
                    if (TryParseBool(value, out var charging))
                    {
                        isCharging = charging;
                    }

                    break;
                case "Voltage":
                    if (TryParseInteger(value, out var voltage))
                    {
                        voltageMilliVolts = voltage;
                    }

                    break;
                case "InstantAmperage":
                    if (TryParseInteger(value, out var amperage))
                    {
                        instantAmperageMilliAmps = amperage;
                    }

                    break;
                case "CycleCount":
                    // Informational for the report (the collector does not read it — #118
                    // scope): parsed with the same narrow integer rule.
                    if (TryParseInteger(value, out var cycles))
                    {
                        cycleCount = cycles;
                    }

                    break;
                case "PowerTelemetryData":
                    telemetryBlock = value.Length > 0 && value[0] == '{' ? value : null;
                    telemetryBlockFound = telemetryBlock is not null;
                    break;
            }
        }

        long? systemPowerIn = null;
        long? systemVoltageIn = null;
        long? systemCurrentIn = null;
        if (telemetryBlock is { } block)
        {
            var telemetry = ParseTelemetryIntegers(block);
            if (telemetry.TryGetValue("SystemPowerIn", out var powerIn))
            {
                systemPowerIn = powerIn;
            }

            if (telemetry.TryGetValue("SystemVoltageIn", out var voltageIn))
            {
                systemVoltageIn = voltageIn;
            }

            if (telemetry.TryGetValue("SystemCurrentIn", out var currentIn))
            {
                systemCurrentIn = currentIn;
            }
        }

        return new IRegFacts(
            nodeFound,
            telemetryBlockFound,
            externalConnected,
            isCharging,
            voltageMilliVolts,
            instantAmperageMilliAmps,
            cycleCount,
            systemPowerIn,
            systemVoltageIn,
            systemCurrentIn);
    }

    /// <summary>
    /// One top-level property line: <c>"Key" = Value</c> — whitespace REQUIRED on both
    /// sides of the <c>=</c> (the top-level convention; nested dictionary entries print
    /// <c>"Key"=Value</c> without it and are therefore never picked up). The value is the
    /// rest of the line (an inline <c>{...}</c> dictionary included).
    /// </summary>
    private static bool TryParseTopLevelProperty(string line, out string key, out string value)
    {
        key = string.Empty;
        value = string.Empty;

        var trimmed = line.TrimStart();
        var openQuote = trimmed.IndexOf('"');
        if (openQuote < 0)
        {
            return false; // no property on this line (tree furniture, continuation, ...)
        }

        var closeQuote = trimmed.IndexOf('"', openQuote + 1);
        if (closeQuote < 0)
        {
            return false;
        }

        key = trimmed[(openQuote + 1)..closeQuote];
        if (key.Length == 0)
        {
            return false;
        }

        var afterKey = trimmed[(closeQuote + 1)..];
        var cursor = 0;
        while (cursor < afterKey.Length && afterKey[cursor] == ' ')
        {
            cursor++;
        }

        if (cursor >= afterKey.Length || afterKey[cursor] != '=')
        {
            return false; // not the top-level shape (e.g. a nested "Key"=Value line)
        }

        cursor++;
        var valueStart = cursor;
        while (cursor < afterKey.Length && afterKey[cursor] == ' ')
        {
            cursor++;
        }

        if (cursor == valueStart)
        {
            return false; // no whitespace after '=' — not the top-level convention
        }

        value = afterKey[valueStart..].Trim();
        return value.Length > 0;
    }

    /// <summary>
    /// The flat integer pairs of a PowerTelemetryData block: <c>"Key"=Value</c> with an
    /// integer value (the trusted fields are all integers; strings, floats, booleans and
    /// nested shapes are IGNORED — narrow parse, version-volatile layout: a field that
    /// changes shape degrades to "not readable", never to a guessed value).
    /// </summary>
    private static Dictionary<string, long> ParseTelemetryIntegers(string block)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        var i = 0;
        while (i < block.Length)
        {
            if (block[i] != '"')
            {
                i++;
                continue;
            }

            var keyEnd = block.IndexOf('"', i + 1);
            if (keyEnd < 0)
            {
                break;
            }

            var key = block[(i + 1)..keyEnd];
            i = keyEnd + 1;

            while (i < block.Length && block[i] == ' ')
            {
                i++;
            }

            if (i >= block.Length || block[i] != '=')
            {
                continue; // no '=' after the key — skip to the next pair attempt
            }

            i++;
            while (i < block.Length && block[i] == ' ')
            {
                i++;
            }

            var valueStart = i;
            while (i < block.Length && block[i] is >= '0' and <= '9' or '-')
            {
                i++;
            }

            var token = block[valueStart..i];
            if (key.Length > 0
                && token.Length > 0
                && long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                result[key] = parsed;
            }

            // Step past the pair: to the next ',' or '}' (the value may be a non-integer
            // shape — a string with a comma inside only makes this scan skip ahead, which
            // the next quote-search recovers from; untrusted shapes are ignored anyway).
            while (i < block.Length && block[i] != ',' && block[i] != '}')
            {
                i++;
            }

            if (i < block.Length)
            {
                i++;
            }
        }

        return result;
    }

    private static bool TryParseBool(string value, out bool result)
    {
        switch (value)
        {
            case "Yes":
                result = true;
                return true;
            case "No":
                result = false;
                return true;
            default:
                result = false;
                return false; // anything else (0/1 integers, garbage) — not readable, never guessed
        }
    }

    private static bool TryParseInteger(string value, out long result) =>
        long.TryParse(value, NumberStyles.Integer | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out result);
}
