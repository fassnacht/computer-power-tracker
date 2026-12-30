using System.Globalization;
using Cpt.Collectors.Linux;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Microsoft.Extensions.Logging;

namespace Cpt.Collectors.macOS;

/// <summary>
/// macOS whole-system power sensor (ticket #118): the machine's TOTAL power draw — the
/// one number that answers "how much power is this machine drawing right now?" — fed by
/// whichever of two complementary <c>ioreg</c> sources is meaningful in the current power
/// state. This overrides the #46 product decision ("the product does not collect
/// power-supply sensors") FOR THIS SOURCE ONLY (maintainer decision, 2026-12-30); battery
/// sensors beyond the system-power computation remain out of scope.
/// <para>
/// <b>Source selection — the state machine (the ticket's table):</b> the power state comes
/// from the unprivileged <c>ioreg -rn AppleSmartBattery</c> dump, and exactly ONE source
/// delivers a value at a time:
/// <list type="bullet">
/// <item><description><b>On battery</b> (<c>ExternalConnected = No</c>): battery discharge
/// — AppleSmartBattery <c>Voltage</c> × <c>InstantAmperage</c> (the amperage is negative
/// while discharging; mV × mA = µW → W). While CHARGING the same product would be charging
/// power, not load — which is why the battery branch requires a negative amperage (a
/// battery-powered machine always draws current; a zero/positive reading contradicts the
/// state and degrades instead of emitting).</description></item>
/// <item><description><b>On AC</b> (<c>ExternalConnected = Yes</c>): wall input —
/// <c>PowerTelemetryData.SystemPowerIn</c> (mW → W). <b>Charging caveat:</b> while the
/// battery charges, the wall input INCLUDES the charging power — the reading is still the
/// honest wall draw, but it is not the system's load alone (documented in the README too).
/// <c>IsCharging</c> is read as a state fact but is selection-NEUTRAL: both AC sub-states
/// (charging / full) select the wall input — the difference is the caveat above, not the
/// source.</description></item>
/// <item><description><b>Neither delivers a plausible value</b> (state unreadable, source
/// missing, validation failed): NO sensor for that cycle — graceful degradation, never a
/// fabricated value (#53 discipline).</description></item>
/// </list>
/// </para>
/// <para>
/// <b>#53 mitigations for SystemPowerIn (the ticket activated the source the #12 spike
/// had rejected as undocumented PMU telemetry — WITH the validation the spike conditioned
/// on):</b>
/// <list type="number">
/// <item><description><b>Field selection:</b> only <c>SystemPowerIn</c> (+ the
/// <c>SystemVoltageIn</c>/<c>SystemCurrentIn</c> pair for the consistency check) are
/// trusted. The <c>BatteryPower</c> field (charge/discharge power, 0 on AC) and ALL
/// <c>Accumulated*</c>/counter fields are ignored — the spike flagged them as
/// estimate/accumulator fields with volatile semantics.</description></item>
/// <item><description><b>Internal consistency check:</b> <c>SystemVoltageIn ×
/// SystemCurrentIn ≈ SystemPowerIn</c> within <see cref="ConsistencyToleranceRelative"/>
/// (10%) of the reading or <see cref="ConsistencyToleranceFloorMilliWatts"/> (50 mW),
/// whichever is larger — the floor covers the integer-mA/mV quantization (±~10 mW at 20 V)
/// plus PMU sampling skew (0.35% observed on the #12 target hardware, 0.03% on the spike
/// capture). A reading that fails the check is NOT trusted → skipped (debug-once). The
/// check's inputs are MANDATORY: if <c>SystemVoltageIn</c>/<c>SystemCurrentIn</c> are
/// missing or unparseable, the check cannot run and the reading is skipped too — no
/// inputs, no trust.</description></item>
/// <item><description><b>Range plausibility:</b> negative / non-finite / implausible values
/// → skip + debug-once (the PowerMetricsCollector <c>ValidatePower</c> pattern). Bounds:
/// <see cref="MaxSystemPowerWatts"/> (300 W — no laptop system draw exceeds ~150 W
/// sustained; the largest laptop adapters are 140 W, so 300 W is glitch headroom that
/// catches unit confusion — an mW value read as W lands in the thousands), the battery
/// voltage band and the discharge-current band below.</description></item>
/// <item><description><b>Defensive, narrow parsing:</b> the PowerTelemetryData block layout
/// is version-volatile — parse narrowly (the flat integer pairs listed above), degrade to
/// unavailable on ANY parse failure, never fabricate. The battery voltage/current bands
/// (<see cref="MinBatteryVoltageMilliVolts"/>..<see cref="MaxBatteryVoltageMilliVolts"/> mV —
/// every laptop battery pack lives in 3–30 V; <see cref="MaxDischargeAmperageMilliAmps"/>
/// mA — a laptop discharge rarely exceeds ~10 A) bound the discharge computation against
/// glitch facts.</description></item>
/// <item><description><b>Empirical semantics:</b> these fields are NOT Apple-documented —
/// they are validated empirically (this machine + the #12 spike), may change across macOS
/// versions, and the AC-with-charging inflation above applies. The README carries the
/// user-facing caveat.</description></item>
/// </list>
/// </para>
/// <para>
/// <b>No root required — the contrast with <see cref="PowerMetricsCollector"/>:</b> the
/// ioreg sources are readable unprivileged (spike-verified on the #12 target hardware), so
/// this collector has NO elevation gate: a non-elevated run still delivers
/// <c>system-0.system_power</c> while the powermetrics-gated cpu/gpu sensors stay absent.
/// One <c>ioreg -rn AppleSmartBattery</c> run per sampling cycle (the powermetrics/
/// nvidia-smi pattern); <see cref="IProcessRunner"/> never throws.
/// </para>
/// <para>
/// <b>Keys:</b> one machine → the instance index is always 0 (stable by construction —
/// there is nothing to enumerate). Key <c>system-0.system_power</c> (W), display name
/// "System Power", kind <see cref="SensorKind.Hardware"/> (the default — a direct reading;
/// the #88 taxonomy is unchanged). The formula has NO system part (#118 scope: the sensor
/// is a plain hardware sensor), so under the #88 publish defaults it publishes only via
/// <c>publish.hardware: true</c> or an explicit alias/topic override — the gate is
/// unchanged.
/// </para>
/// <para>
/// <b>Resilience:</b> every degradation is debug-once per persistent condition
/// (DebugOnceLogger): ioreg unavailable, power state unreadable, battery state incoherent,
/// battery facts implausible, wall-input telemetry missing/incomplete, wall-input reading
/// implausible, consistency check failed. A 0 W wall reading is published like anywhere
/// else (legitimate idle; the #78 plausibility guard is a downstream concern) — but a
/// zero/positive amperage on BATTERY is incoherent (see above) and degrades. The
/// <c>collector.components.system</c> toggle is respected (config read once at startup);
/// with the group disabled the tool is never run (level-1-first).
/// </para>
/// <para>
/// <b>Thread safety:</b> <see cref="ReadAsync"/> assumes sequential callers — the host's
/// single sampling loop drives all collectors (the PowerMetricsCollector posture). All
/// per-cycle state is method-local (the facts are re-parsed every cycle — the power state
/// is exactly what changes); only the debug-once logger's dedup set carries state (it
/// locks internally).
/// </para>
/// </summary>
public sealed class SystemPowerCollector : ISensorCollector
{
    /// <summary>Stable collector name.</summary>
    public const string CollectorName = "systempower";

    private const string IRegExecutable = "ioreg";

    /// <summary>
    /// The unprivileged registry dump of the battery node (the #12 spike's command,
    /// verified readable without elevation on the target hardware). One run per cycle.
    /// </summary>
    private static readonly IReadOnlyList<string> IRegArguments = ["-rn", "AppleSmartBattery"];

    private static readonly TimeSpan IRegTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The whole-system power bound (W): no laptop system draw exceeds ~150 W sustained
    /// (the largest laptop adapters are 140 W) — 300 W is 2× headroom and still catches
    /// unit-confusion glitches (an mW value read as W lands in the thousands).
    /// </summary>
    internal const double MaxSystemPowerWatts = 300.0;

    /// <summary>The same bound in the wall input's reported unit (mW).</summary>
    internal const long MaxSystemPowerMilliWatts = 300_000;

    /// <summary>Battery voltage band, mV: every laptop battery pack lives in 3–30 V.</summary>
    internal const long MinBatteryVoltageMilliVolts = 3_000;
    internal const long MaxBatteryVoltageMilliVolts = 30_000;

    /// <summary>
    /// Discharge current magnitude bound, mA: a laptop discharge rarely exceeds ~10 A —
    /// 20 A is 2× headroom (the same pattern as the whole-system watt bound) and still
    /// catches unit-confusion glitches.
    /// </summary>
    internal const long MaxDischargeAmperageMilliAmps = 20_000;

    /// <summary>
    /// The #53 consistency-check tolerance: relative share of the reading (10%) or an
    /// absolute floor (50 mW — the integer-mA/mV quantization at 20 V is ±~10 mW, and the
    /// PMU fields are sampled with skew: 0.35% observed, 0.03% on the spike capture).
    /// </summary>
    internal const double ConsistencyToleranceRelative = 0.10;
    internal const double ConsistencyToleranceFloorMilliWatts = 50.0;

    private readonly DebugOnceLogger _debugOnce;
    private readonly CollectorOptions _options;
    private readonly IProcessRunner _processRunner;

    /// <param name="logger">Collector diagnostics (debug-once policy; see class remarks).</param>
    /// <param name="options">Config snapshot; the <c>system</c> component toggle is consulted.</param>
    /// <param name="processRunner">Process seam for ioreg (tests inject a fake; never spawns in unit tests).</param>
    public SystemPowerCollector(
        ILogger<SystemPowerCollector> logger,
        CollectorOptions options,
        IProcessRunner processRunner)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(processRunner);

        _debugOnce = new DebugOnceLogger(logger);
        _options = options;
        _processRunner = processRunner;
    }

    /// <inheritdoc />
    public string Name => CollectorName;

    /// <inheritdoc />
    public async Task<IReadOnlyList<SensorSample>> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Level-1 toggle first: with the system group disabled there is nothing to
        // collect — do not even run the tool (the PowerMetricsCollector pattern).
        if (!ComponentToggles.IsEnabled(_options, ComponentGroup.System))
        {
            return [];
        }

        var stdout = await _processRunner
            .RunAsync(IRegExecutable, IRegArguments, IRegTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (stdout is null)
        {
            // The gpu:nvidia-unavailable / powermetrics:unavailable pattern: one Debug
            // line, no sensors, no spam — and never a fabricated value (#53).
            _debugOnce.Log(
                "systempower:ioreg-unavailable",
                "systempower: the ioreg dump could not be read (ioreg not available, failed, timed out or exited non-zero) — no whole-system power sensor this cycle.");
            return [];
        }

        var facts = ParseFacts(stdout);

        if (facts.ExternalConnected is not { } externalConnected)
        {
            // The state machine's anchor fact is unreadable (no battery node, no
            // ExternalConnected, or a value that is not Yes/No): neither source can be
            // selected — degrade, never guess.
            _debugOnce.Log(
                "systempower:unknown-power-state",
                "systempower: the power state is unreadable (the ioreg dump carries no ExternalConnected fact) — no whole-system power sensor this cycle; the source is never guessed (#53).");
            return [];
        }

        return externalConnected
            ? ReadWallInput(facts)
            : ReadBatteryDischarge(facts);
    }

    /// <summary>
    /// The AC branch (ticket #118's table): wall input — <c>SystemPowerIn</c> (mW → W),
    /// guarded by the #53 mitigations (range plausibility + the internal consistency
    /// check). While the battery charges, the reading INCLUDES the charging power — the
    /// honest wall draw, documented (README + class remarks); <c>IsCharging</c> does not
    /// change the selection (both AC sub-states take the wall input).
    /// </summary>
    private IReadOnlyList<SensorSample> ReadWallInput(IRegFacts facts)
    {
        if (facts.SystemPowerInMilliWatts is not { } powerMilliWatts)
        {
            _debugOnce.Log(
                "systempower:telemetry-unavailable",
                "systempower: wall-input telemetry is unavailable (the PowerTelemetryData block or its SystemPowerIn field is missing/unparseable — the layout is version-volatile; parse narrowly, degrade, never fabricate) — no whole-system power sensor this cycle.");
            return [];
        }

        if (powerMilliWatts < 0 || powerMilliWatts > MaxSystemPowerMilliWatts)
        {
            // The ValidatePower pattern (#53): power draw cannot be negative (#45) and no
            // laptop system exceeds the bound — a glitch, skipped once, never zero-filled.
            _debugOnce.Log(
                "systempower:implausible",
                "systempower: skipping the wall-input reading — SystemPowerIn = {Value} mW is negative or implausible (> {Max} mW); the sensor stays absent this cycle (never fabricated — #53).",
                powerMilliWatts.ToString(CultureInfo.InvariantCulture),
                MaxSystemPowerMilliWatts.ToString(CultureInfo.InvariantCulture));
            return [];
        }

        // The #53 consistency check: SystemVoltageIn × SystemCurrentIn ≈ SystemPowerIn.
        // The inputs are MANDATORY — without them the check cannot run, and an unvalidated
        // reading from a source the spike rejected is exactly what #118 conditioned on
        // validation: no inputs, no trust.
        if (facts.SystemVoltageInMilliVolts is not { } voltageInMilliVolts || voltageInMilliVolts <= 0
            || facts.SystemCurrentInMilliAmps is not { } currentInMilliAmps || currentInMilliAmps < 0)
        {
            _debugOnce.Log(
                "systempower:telemetry-unavailable",
                "systempower: wall-input telemetry is incomplete (SystemVoltageIn/SystemCurrentIn missing or incoherent — the #53 consistency check cannot run) — the SystemPowerIn reading is not trusted and no whole-system power sensor is emitted this cycle (never fabricated).");
            return [];
        }

        var productMilliWatts = voltageInMilliVolts * (double)currentInMilliAmps / 1000.0; // mV × mA = µW → mW
        var toleranceMilliWatts = Math.Max(
            ConsistencyToleranceRelative * powerMilliWatts,
            ConsistencyToleranceFloorMilliWatts);
        if (Math.Abs(productMilliWatts - powerMilliWatts) > toleranceMilliWatts)
        {
            _debugOnce.Log(
                "systempower:telemetry-inconsistent",
                "systempower: rejecting SystemPowerIn — the #53 internal consistency check failed (SystemVoltageIn × SystemCurrentIn = {Product} mW vs SystemPowerIn = {Power} mW; tolerance {Tolerance} mW). The reading is not trusted; no whole-system power sensor this cycle (never fabricated).",
                productMilliWatts.ToString("0.##", CultureInfo.InvariantCulture),
                powerMilliWatts.ToString(CultureInfo.InvariantCulture),
                toleranceMilliWatts.ToString("0.##", CultureInfo.InvariantCulture));
            return [];
        }

        return [BuildSensor(powerMilliWatts / 1000.0)]; // mW → W
    }

    /// <summary>
    /// The battery branch (ticket #118's table): discharge — <c>Voltage</c> ×
    /// <c>InstantAmperage</c> (mV × mA = µW → W; the amperage is NEGATIVE while
    /// discharging, so the product is negated to a positive draw). The branch requires a
    /// negative amperage: a machine reporting battery power (ExternalConnected = No) is
    /// ALWAYS drawing current — a zero/positive reading contradicts the state (a
    /// just-unplugged transition window, a stale fact) and degrades instead of emitting a
    /// misleading figure. The facts are bounded (voltage band, current band, result bound)
    /// against glitch values; every failure degrades to no sensor (#53).
    /// </summary>
    private IReadOnlyList<SensorSample> ReadBatteryDischarge(IRegFacts facts)
    {
        if (facts.InstantAmperageMilliAmps is not { } amperageMilliAmps || amperageMilliAmps >= 0)
        {
            _debugOnce.Log(
                "systempower:battery-not-discharging",
                "systempower: the machine reports battery power (ExternalConnected = No) but InstantAmperage is missing or not negative — a battery-powered machine always draws current, so the facts are incoherent; no whole-system power sensor this cycle (never fabricated — #53).");
            return [];
        }

        if (amperageMilliAmps < -MaxDischargeAmperageMilliAmps)
        {
            _debugOnce.Log(
                "systempower:battery-implausible",
                "systempower: skipping the battery discharge computation — InstantAmperage = {Value} mA exceeds the {Max} mA discharge band; the sensor stays absent this cycle (never fabricated — #53).",
                amperageMilliAmps.ToString(CultureInfo.InvariantCulture),
                MaxDischargeAmperageMilliAmps.ToString(CultureInfo.InvariantCulture));
            return [];
        }

        if (facts.VoltageMilliVolts is not { } voltageMilliVolts)
        {
            _debugOnce.Log(
                "systempower:battery-implausible",
                "systempower: skipping the battery discharge computation — Voltage is missing from the ioreg dump; the sensor stays absent this cycle (never fabricated — #53).");
            return [];
        }

        if (voltageMilliVolts < MinBatteryVoltageMilliVolts || voltageMilliVolts > MaxBatteryVoltageMilliVolts)
        {
            _debugOnce.Log(
                "systempower:battery-implausible",
                "systempower: skipping the battery discharge computation — Voltage = {Value} mV is outside the {Min}–{Max} mV battery band; the sensor stays absent this cycle (never fabricated — #53).",
                voltageMilliVolts.ToString(CultureInfo.InvariantCulture),
                MinBatteryVoltageMilliVolts.ToString(CultureInfo.InvariantCulture),
                MaxBatteryVoltageMilliVolts.ToString(CultureInfo.InvariantCulture));
            return [];
        }

        var watts = -(voltageMilliVolts * (double)amperageMilliAmps) / 1_000_000.0; // µW → W, negated (A < 0)
        if (!double.IsFinite(watts) || watts > MaxSystemPowerWatts)
        {
            // Pure defense for the finite check (the bounded facts above cannot produce a
            // non-finite product); the watt bound catches incoherent fact combinations.
            _debugOnce.Log(
                "systempower:battery-implausible",
                "systempower: skipping the battery discharge computation — the computed draw {Value} W is non-finite or beyond the {Max} W whole-system bound; the sensor stays absent this cycle (never fabricated — #53).",
                watts.ToString("0.###", CultureInfo.InvariantCulture),
                MaxSystemPowerWatts.ToString(CultureInfo.InvariantCulture));
            return [];
        }

        return [BuildSensor(watts)];
    }

    private static SensorSample BuildSensor(double watts) => new()
    {
        Key = SensorKeys.Build(ComponentGroup.System, 0, "system_power"), // one machine: index always 0
        Component = ComponentGroup.System,
        Type = SensorType.Power, // power-only cut (ticket #45)
        Value = watts,
        Name = "System Power",
        // Kind: SensorKind.Hardware (the default) — a direct hardware reading; the #88
        // taxonomy is unchanged (the sensor is NOT a formula part).
    };

    // ---- ioreg parsing (narrow + defensive — the #53 mitigation for the version-volatile
    // PowerTelemetryData layout; ANY parse failure degrades to "fact unreadable", never a
    // guessed value). The dump is ioreg's plist-ish text: the AppleSmartBattery node's
    // top-level properties print as  |   "Key" = Value (whitespace around '='), while
    // nested dictionary entries print INLINE as "Key"=Value (no whitespace) — the
    // whitespace requirement is what keeps nested look-alikes (ChargerData's IsCharging,
    // BatteryData's BatteryPower) out of the top-level scan. The node's properties print
    // BEFORE its children, so the scan anchors on the node's class line and stops at the
    // first child node ( "+-o " ) — child-instance properties never leak in.

    /// <summary>
    /// The facts the state machine reads (ticket #118). Every fact is nullable: missing or
    /// unparseable = unreadable (the state machine degrades per branch — never guesses).
    /// </summary>
    /// <param name="ExternalConnected">The anchor fact: on AC (true) vs on battery (false).</param>
    /// <param name="IsCharging">Read as a state fact but selection-neutral (see the class remarks — the charging caveat is documentation, not a source switch).</param>
    /// <param name="VoltageMilliVolts">The battery voltage (mV) — the discharge computation's voltage factor.</param>
    /// <param name="InstantAmperageMilliAmps">The instantaneous current (mA; negative while discharging).</param>
    /// <param name="SystemPowerInMilliWatts">The wall input (mW) — the AC branch's source.</param>
    /// <param name="SystemVoltageInMilliVolts">The wall voltage (mV) — consistency-check input.</param>
    /// <param name="SystemCurrentInMilliAmps">The wall current (mA) — consistency-check input.</param>
    private readonly record struct IRegFacts(
        bool? ExternalConnected,
        bool? IsCharging,
        long? VoltageMilliVolts,
        long? InstantAmperageMilliAmps,
        long? SystemPowerInMilliWatts,
        long? SystemVoltageInMilliVolts,
        long? SystemCurrentInMilliAmps);

    /// <summary>
    /// Parses the facts from one <c>ioreg -rn AppleSmartBattery</c> dump (see the parsing
    /// remarks above). A dump without the battery node (a desktop Mac) yields all-null
    /// facts → the state machine's unknown-state degradation.
    /// </summary>
    private static IRegFacts ParseFacts(string stdout)
    {
        bool? externalConnected = null;
        bool? isCharging = null;
        long? voltageMilliVolts = null;
        long? instantAmperageMilliAmps = null;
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
                    // Overwrite only on a successful parse: a stray nested line that does
                    // not parse as Yes/No must never un-set a real fact.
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
                case "PowerTelemetryData":
                    telemetryBlock = value.Length > 0 && value[0] == '{' ? value : null;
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
            externalConnected,
            isCharging,
            voltageMilliVolts,
            instantAmperageMilliAmps,
            systemPowerIn,
            systemVoltageIn,
            systemCurrentIn);
    }

    /// <summary>
    /// One top-level property line: <c>"Key" = Value</c> — whitespace REQUIRED on both
    /// sides of the <c>=</c> (the top-level convention; nested dictionary entries print
    /// <c>"Key"=Value</c> without it and are therefore never picked up). The value is the
    /// rest of the line (an inline <c>{...}</c> dictionary included — the caller decides
    /// what shape it expects).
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
    /// integer value (the fields this collector trusts are all integers; strings, floats,
    /// booleans and nested shapes are IGNORED — narrow parse, version-volatile layout: a
    /// field that changes shape degrades to "unreadable", never to a guessed value).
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
                return false; // anything else (0/1 integers, garbage) — unreadable, never guessed
        }
    }

    private static bool TryParseInteger(string value, out long result) =>
        long.TryParse(value, NumberStyles.Integer | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out result);
}
