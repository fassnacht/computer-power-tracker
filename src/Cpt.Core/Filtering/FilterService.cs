using Cpt.Core.Configuration;
using Cpt.Core.Sensors;

namespace Cpt.Core.Filtering;

/// <summary>
/// The sensor filter pipeline (ticket #6): the single, pure transformation between the
/// collectors and everything downstream (MQTT state publishing, Home Assistant
/// discovery, the Phase 5 power estimation, #7). Input: one sampling cycle's raw sensor
/// set + the <c>collector</c> config; output: the filtered/transformed set + the
/// diagnostics the host should report.
/// <para>
/// <b>Pipeline order (the ticket's contract):</b>
/// <list type="number">
/// <item><description><b>Component-group toggles</b> (<c>collector.components</c>) —
/// ABSOLUTE: a disabled group's sensors never reach the later stages, and no override
/// can resurrect them. Mirrors the collectors' level-1 semantics (groups missing from
/// the config are enabled).</description></item>
/// <item><description><b>Include/exclude glob patterns</b> (<c>sensor_filters.
/// include/exclude</c>) — matched against the sensor KEY (<see cref="SensorGlob"/> for
/// the dialect). INCLUDE BEATS EXCLUDE on a dual match; a non-empty include list acts
/// as a whitelist (a sensor matching no include pattern is dropped even without an
/// exclude match).</description></item>
/// <item><description><b>Per-sensor overrides</b> (<c>sensor_filters.overrides</c>,
/// keyed by the full normalized sensor key): <c>enabled: false</c> drops the sensor,
/// <c>enabled: true</c> forces it on — overriding the pattern result (but never
/// a toggle drop) and exempting it from dedup suppression (explicit user intent
/// beats a default rule); <c>name</c>/<c>topic_key</c>/<c>multiplier</c> transform
/// the output sensor.</description></item>
/// <item><description><b>Default dedup rules</b> (<see cref="SensorDedupRules"/>) —
/// suppress lower-priority duplicates from the OUTPUT set (the ticket's example: RAPL
/// preferred over a motherboard sensor measuring CPU power). The published set is the
/// deduped set — Phase 5's estimation consumes exactly this.</description></item>
/// </list>
/// <para>
/// <b>Stage history (ticket #45, power-only cut):</b> a second stage — a sensor-type
/// allow-list (<c>sensor_filters.types</c>, ticket #6) — sat between the toggles and
/// the patterns. With <see cref="SensorType"/> reduced to a single value (Power) it can
/// no longer exclude anything, so the stage is removed; a stale <c>types:</c> config
/// key gets the loader's "unknown configuration key ... (ignored)" warning and is
/// dropped (inert, never fatal).
/// </para>
/// After the stages: resolved topic-key collision detection (two survivors resolving
/// to the same MQTT topic key via overrides would duplicate states/entities — the whole
/// collision group is dropped with a warning; duplicates of the same RAW key are a
/// collector-registration bug owned by the duplicate-key guard, not by this check) and
/// the final projection (overrides + multiplier folded into new sensor instances).
/// </para>
/// <para>
/// <b>Purity:</b> the method never logs, never mutates its inputs (the sensor list,
/// the sensor records and the config are all read-only here — output sensors are new
/// instances), and is deterministic: the same input yields the same output and the
/// same diagnostics. Everything user-configurable degrades to a Warning diagnostic +
/// sane fallback (unknown/invalid override keys and values, malformed globs, topic-key
/// collisions) — never fatal (ticket #6 tolerance posture; the config LOADER keeps its
/// existing fatal/non-fatal split, unchanged).
/// </para>
/// <para>
/// <b>Logging policy (host side):</b> the pipeline reports diagnostics as data; the
/// sampling loop logs each distinct <see cref="FilterDiagnostic.ConditionKey"/> at most
/// ONCE PER RUN — hardware varies per machine (an override for a sensor this machine
/// does not report must not spam the log every cycle), but a condition that recurs is
/// the same condition, not a new one.
/// </para>
/// </summary>
public static class FilterService
{
    /// <summary>
    /// Runs the pipeline over one sampling cycle's raw sensor set.
    /// </summary>
    /// <param name="rawSensors">
    /// The merged collector output (sorted by key — the sampling loop's order);
    /// not mutated, output preserves the relative order.
    /// </param>
    /// <param name="options">
    /// The <c>collector</c> config section (toggles + <c>sensor_filters</c>); treated
    /// as read-only. Nullable members (direct construction without the loader's
    /// normalization) degrade to their defaults — pass-through.
    /// </param>
    /// <returns>The filtered/transformed set + diagnostics (see <see cref="FilterResult"/>).</returns>
    public static FilterResult Filter(IReadOnlyList<HardwareSensor> rawSensors, CollectorOptions options)
    {
        ArgumentNullException.ThrowIfNull(rawSensors);
        ArgumentNullException.ThrowIfNull(options);

        var diagnostics = new List<FilterDiagnostic>();
        SensorFilterOptions? filters = options.SensorFilters;

        // Pattern normalization (once per call): the trimmed glob patterns (stage 2);
        // empty/whitespace-only patterns are malformed config — warn + ignore, never
        // fatal.
        var includePatterns = NormalizePatterns(filters?.Include, "include", diagnostics);
        var excludePatterns = NormalizePatterns(filters?.Exclude, "exclude", diagnostics);

        // Unknown override keys are checked against the RAW set (before any stage drops
        // anything): a key matching a sensor the pipeline later drops is NOT unknown —
        // the user configured it deliberately and the drop is configured behavior.
        var overrides = filters?.Overrides;
        if (overrides is { Count: > 0 })
        {
            ReportUnknownOverrideKeys(overrides, rawSensors, diagnostics);
        }

        // Stages 1-3: toggles → globs → overrides. The survivors keep their
        // RAW keys (dedup rules and the collision check key off raw identity / resolved
        // topic keys respectively); resolved name/topic_key/value travel as a separate
        // resolution folded into the output by the final projection.
        var survivors = new List<Survivor>(rawSensors.Count);
        var explicitlyEnabledKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var sensor in rawSensors)
        {
            // Stage 1 — component-group toggle (absolute).
            if (!IsGroupEnabled(options, sensor.Component))
            {
                continue;
            }

            // Stage 2 — include/exclude globs (include beats exclude; non-empty include
            // is a whitelist). The verdict is provisional: an explicit `enabled: true`
            // override flips it in stage 3 (toggles stay absolute). Ticket #45: the
            // pre-cut sensor-type allow-list stage (old stage 2) is gone — every sensor
            // is power, an allow-list can no longer exclude anything.
            var passesPatterns = PassesPatterns(sensor.Key, includePatterns, excludePatterns);

            // Stage 3 — per-sensor overrides.
            var sensorOverride = overrides?.GetValueOrDefault(sensor.Key);
            if (sensorOverride?.Enabled == false)
            {
                continue; // `enabled: false` drops the sensor
            }

            if (!passesPatterns && sensorOverride?.Enabled != true)
            {
                continue; // a stage-2 drop stands (no explicit force-on)
            }

            if (sensorOverride?.Enabled == true)
            {
                // Force-on: re-admits from the pattern stage AND exempts the
                // sensor from dedup suppression (stage 4) — explicit user intent.
                explicitlyEnabledKeys.Add(sensor.Key);
            }

            var resolution = ResolveOverrides(sensor, sensorOverride, diagnostics);
            survivors.Add(new Survivor(sensor, resolution));
        }

        // Stage 4 — default dedup rules (suppress lower-priority duplicates from the
        // output set; explicit `enabled: true` exempts).
        var survivorSensors = survivors.Select(survivor => survivor.Sensor).ToArray();
        var dedupedKeys = SensorDedupRules.Apply(survivorSensors, explicitlyEnabledKeys, diagnostics)
            .Select(sensor => sensor.Key)
            .ToHashSet(StringComparer.Ordinal);
        var afterDedup = survivors.Where(survivor => dedupedKeys.Contains(survivor.Sensor.Key)).ToList();

        // Resolved topic-key collisions: two survivors resolving to the same MQTT topic
        // key would produce duplicate state topics / HA entities. Drop the WHOLE group
        // with a warning — the established posture for ambiguous keys; `enabled: true`
        // exempts from dedup preferences, not from a correctness collision. A group only
        // counts when at least one member carries an explicit topic_key override:
        // duplicates of the SAME raw key (no override involved) are a collector
        // registration bug owned by the duplicate-key guard (warn + skip at publishing)
        // — the filter must not change that established behavior.
        var collisionGroups = afterDedup
            .GroupBy(survivor => survivor.Resolution.TopicKey ?? survivor.Sensor.Key, StringComparer.Ordinal)
            .Where(group => group.Count() > 1 && group.Any(survivor => survivor.Resolution.TopicKey is not null))
            .ToList();
        if (collisionGroups.Count > 0)
        {
            var collidedKeys = collisionGroups
                .SelectMany(group => group)
                .Select(survivor => survivor.Sensor.Key)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var group in collisionGroups)
            {
                diagnostics.Add(new FilterDiagnostic(
                    FilterDiagnosticLevel.Warning,
                    "filter:topic-key-collision:" + group.Key,
                    $"Topic key '{group.Key}' is resolved by {group.Count()} sensors " +
                    $"({string.Join(", ", group.Select(survivor => survivor.Sensor.Key))}) — all of them are dropped " +
                    "(duplicate MQTT topics / Home Assistant entities); make the resolved topic keys unique."));
            }
            afterDedup = afterDedup.Where(survivor => !collidedKeys.Contains(survivor.Sensor.Key)).ToList();
        }

        // Final projection: fold the resolved overrides + multiplier into output sensors
        // (new instances — untouched survivors pass through as the original records).
        var output = new List<HardwareSensor>(afterDedup.Count);
        foreach (var survivor in afterDedup)
        {
            var sensor = survivor.Sensor;
            var resolution = survivor.Resolution;
            output.Add(resolution.Applied
                ? sensor with
                {
                    Name = resolution.Name ?? sensor.Name,
                    Key = resolution.TopicKey ?? sensor.Key,
                    Value = resolution.Value,
                }
                : sensor);
        }

        return new FilterResult
        {
            Sensors = output,
            Diagnostics = diagnostics,
        };
    }

    /// <summary>
    /// Stage 1 helper: whether a component group is enabled. Mirrors the collectors'
    /// <c>ComponentToggles.IsEnabled</c> semantics — groups missing from the config are
    /// enabled by default. <see cref="ComponentGroup.None"/> (a collector bug) has no
    /// toggle and passes through: downstream guards handle it exactly as before the
    /// filter existed.
    /// </summary>
    private static bool IsGroupEnabled(CollectorOptions options, ComponentGroup group)
    {
        if (group == ComponentGroup.None || options.Components is not { } components)
        {
            return true;
        }

        if (!components.TryGetValue(group.ToKey(), out var toggle))
        {
            return true;
        }

        return toggle is null || toggle.Enabled;
    }

    /// <summary>
    /// Trims the configured patterns; empty/whitespace-only entries are reported
    /// (warn + ignore — never fatal) and skipped.
    /// </summary>
    private static IReadOnlyList<string> NormalizePatterns(List<string>? patterns, string section, List<FilterDiagnostic> diagnostics)
    {
        if (patterns is null or { Count: 0 })
        {
            return [];
        }

        var normalized = new List<string>(patterns.Count);
        foreach (var pattern in patterns)
        {
            if (SensorGlob.TryNormalize(pattern, out var trimmed))
            {
                normalized.Add(trimmed);
            }
            else
            {
                diagnostics.Add(new FilterDiagnostic(
                    FilterDiagnosticLevel.Warning,
                    $"filter:glob-invalid:{section}:{pattern}",
                    $"collector.sensor_filters.{section} contains an empty or whitespace-only pattern — ignored " +
                    "(patterns match sensor keys; see the '*'/'?' glob dialect)."));
            }
        }

        return normalized;
    }

    /// <summary>
    /// Stage 2: the include/exclude verdict for one key — include beats exclude on a
    /// dual match (checked first); a non-empty include list is a whitelist (no include
    /// match → dropped even without an exclude match); an empty include list means
    /// "no whitelist" (exclude-only filtering).
    /// </summary>
    private static bool PassesPatterns(string key, IReadOnlyList<string> includePatterns, IReadOnlyList<string> excludePatterns)
    {
        foreach (var pattern in includePatterns)
        {
            if (SensorGlob.Match(pattern, key))
            {
                return true; // include wins — even against a matching exclude
            }
        }

        foreach (var pattern in excludePatterns)
        {
            if (SensorGlob.Match(pattern, key))
            {
                return false;
            }
        }

        return includePatterns.Count == 0;
    }

    /// <summary>
    /// Tickets #6 unknown-key warnings: every override key matching NO raw sensor is
    /// reported (once per run, host side) — syntactically invalid keys ("not a valid
    /// sensor key") and valid-but-absent keys ("hardware-dependent") get distinct
    /// messages. Never fatal.
    /// </summary>
    private static void ReportUnknownOverrideKeys(
        Dictionary<string, SensorOverrideOptions> overrides,
        IReadOnlyList<HardwareSensor> rawSensors,
        List<FilterDiagnostic> diagnostics)
    {
        var rawKeys = rawSensors.Select(sensor => sensor.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var (key, _) in overrides)
        {
            if (rawKeys.Contains(key))
            {
                continue;
            }

            if (IsValidSensorKeyShape(key))
            {
                diagnostics.Add(new FilterDiagnostic(
                    FilterDiagnosticLevel.Warning,
                    "filter:override-key-unmatched:" + key,
                    $"Override '{key}' matched no sensor this cycle — ignored (hardware-dependent: the override " +
                    "applies on machines that report the sensor)."));
            }
            else
            {
                diagnostics.Add(new FilterDiagnostic(
                    FilterDiagnosticLevel.Warning,
                    "filter:override-key-invalid:" + key,
                    $"Override key '{key}' is not a valid sensor key (sensor key schemes: " +
                    "<component>-<index>.<role>, e.g. 'cpu-0.package_power0'; or " +
                    "calculated.<subsystem>.<name>, e.g. 'calculated.system.overall') — ignored."));
            }
        }
    }

    /// <summary>
    /// Validates an override key against the <see cref="SensorKeys"/> schemes: the hardware
    /// scheme <c>&lt;component&gt;-&lt;index&gt;.&lt;role&gt;</c> — a known component-group key
    /// (lowercase — case-sensitive like the rest of the key grammar), a non-negative
    /// decimal index without leading zeros (the canonical form <see cref="SensorKeys.Build"/>
    /// emits), and a non-empty role slug of <c>[a-z0-9_]</c> — OR the calculated scheme
    /// <c>calculated.&lt;subsystem&gt;.&lt;name&gt;</c> (ticket #84; delegated to
    /// <see cref="SensorKeys.TryParseCalculated"/>, the single source of that grammar's
    /// acceptance rule). Strictness is the point: a near-miss key (e.g.
    /// <c>cpu-0.package_power</c> for <c>cpu-0.package_power0</c>, or
    /// <c>calculated.a.b.c</c> for <c>calculated.system.overall</c>) is the typo the
    /// unknown-key warning exists to catch.
    /// </summary>
    private static bool IsValidSensorKeyShape(string key)
    {
        if (SensorKeys.TryParseCalculated(key, out _, out _))
        {
            return true; // calculated scheme (ticket #84) — its own acceptance rule
        }

        var roleSeparator = key.IndexOf(SensorKeys.RoleSeparator, StringComparison.Ordinal);
        if (roleSeparator <= 0)
        {
            return false; // no '.' (or leading) — not the scheme
        }

        var role = key[(roleSeparator + 1)..];
        if (role.Length == 0)
        {
            return false;
        }

        foreach (var c in role)
        {
            if (!IsRoleCharacter(c))
            {
                return false; // roles are sanitized slugs [a-z0-9_] — no further separators, no uppercase
            }
        }

        var instancePart = key[..roleSeparator];
        var instanceSeparator = instancePart.IndexOf(SensorKeys.InstanceSeparator, StringComparison.Ordinal);
        if (instanceSeparator <= 0)
        {
            return false; // no '-' between component and index
        }

        if (!ComponentGroupExtensions.TryParseKey(instancePart[..instanceSeparator], out _))
        {
            return false; // unknown component group (or wrong case)
        }

        var indexText = instancePart[(instanceSeparator + 1)..];
        if (indexText.Length == 0 || (indexText.Length > 1 && indexText[0] == '0'))
        {
            return false; // empty or leading-zero index — not the canonical form
        }

        foreach (var c in indexText)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsRoleCharacter(char c) =>
        c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_';

    /// <summary>
    /// Stage 3 value resolution: name/topic_key/multiplier overrides, each validated
    /// against its grammar — an invalid value is a Warning diagnostic + fallback to the
    /// raw value (R1's first isolation layer: a blank resolved name/topic_key can never
    /// reach the discovery publisher from here). The multiplier must be finite and
    /// &gt; 0 (zero would zero the reading, a negative would invert the quantity, NaN/∞
    /// are not calibration factors — the config loader already rejects ≤ 0/NaN as fatal;
    /// this runtime guard covers non-finite values and direct construction).
    /// </summary>
    private static OverrideResolution ResolveOverrides(
        HardwareSensor sensor,
        SensorOverrideOptions? sensorOverride,
        List<FilterDiagnostic> diagnostics)
    {
        if (sensorOverride is null)
        {
            return new OverrideResolution(null, null, sensor.Value, false);
        }

        string? resolvedName = null;
        string? resolvedTopicKey = null;
        var value = sensor.Value;
        var applied = false;

        if (sensorOverride.Name is { } name)
        {
            var trimmed = name.Trim();
            if (trimmed.Length == 0)
            {
                diagnostics.Add(new FilterDiagnostic(
                    FilterDiagnosticLevel.Warning,
                    "filter:override-name-blank:" + sensor.Key,
                    $"Override name for '{sensor.Key}' is blank — ignored; keeping the collector's name '{sensor.Name}'."));
            }
            else if (ContainsControlCharacter(trimmed))
            {
                // Review N5 posture: display names are free-form PRINTABLE text (any
                // non-ASCII character, including emoji, is fine) but control characters
                // are rejected — they would break the aligned stdout table, could forge
                // log lines and degrade Home Assistant's entity display. Mirrors the
                // topic_key control-char ban (same tolerance posture: warn + raw fallback).
                diagnostics.Add(new FilterDiagnostic(
                    FilterDiagnosticLevel.Warning,
                    "filter:override-name-invalid:" + sensor.Key,
                    $"Override name for '{sensor.Key}' contains control characters — ignored; keeping the " +
                    $"collector's name '{sensor.Name}'. (Display text may contain any printable characters; " +
                    "control characters break the table, the log lines and Home Assistant's display.)"));
            }
            else
            {
                resolvedName = trimmed;
                applied = true;
            }
        }

        if (sensorOverride.TopicKey is { } topicKey)
        {
            var trimmed = topicKey.Trim();
            if (!IsValidTopicKey(trimmed))
            {
                diagnostics.Add(new FilterDiagnostic(
                    FilterDiagnosticLevel.Warning,
                    "filter:override-topic-key-invalid:" + sensor.Key,
                    $"Override topic_key '{trimmed}' for '{sensor.Key}' is not a single valid MQTT topic level " +
                    "(must be non-empty and free of '/', '+' and '#' — level separators/wildcards — and control " +
                    $"characters) — ignored; keeping '{sensor.Key}'."));
            }
            else
            {
                resolvedTopicKey = trimmed;
                applied = true;
            }
        }

        if (sensorOverride.Multiplier is { } multiplier)
        {
            if (!double.IsFinite(multiplier) || multiplier <= 0)
            {
                diagnostics.Add(new FilterDiagnostic(
                    FilterDiagnosticLevel.Warning,
                    "filter:override-multiplier-invalid:" + sensor.Key,
                    $"Override multiplier '{multiplier}' for '{sensor.Key}' must be a finite number greater than 0 " +
                    "— ignored; the value is left uncalibrated."));
            }
            else
            {
                var product = sensor.Value * multiplier;
                if (!double.IsFinite(product))
                {
                    // Review N6: the PRODUCT must stay finite (e.g. 1e308 × 10 overflows)
                    // — a non-finite reading must never reach the state payload (the
                    // serializer rejects non-finite numbers) or the Phase 5 estimation.
                    // Warn + leave the value uncalibrated (the invalid-multiplier posture).
                    diagnostics.Add(new FilterDiagnostic(
                        FilterDiagnosticLevel.Warning,
                        "filter:override-multiplier-invalid:" + sensor.Key,
                        $"Override multiplier '{multiplier}' for '{sensor.Key}' produces a non-finite reading " +
                        "value — ignored; the value is left uncalibrated."));
                }
                else
                {
                    value = product;
                    applied = true;
                }
            }
        }

        return new OverrideResolution(resolvedName, resolvedTopicKey, value, applied);
    }

    /// <summary>
    /// The topic_key grammar (ticket #6 open decision): a single MQTT topic level —
    /// non-empty after trimming, no <c>/</c> (level separator), no <c>+</c>/<c>#</c>
    /// (wildcards — illegal in a published topic anyway), no control characters (they
    /// break topics and logs). Everything else is allowed: MQTT topic levels accept
    /// any UTF-8 and unique ids accept any characters; stricter character policies
    /// would reject legitimate keys.
    /// <b>Known constraint (review M2):</b> the collision check compares the RAW
    /// resolved keys — it does NOT catch collisions of the SANITIZED discovery form
    /// (HA's discovery-topic sanitizer maps e.g. "cpu power" and "cpu_power" to the
    /// same topic level, so their configs would clobber each other in Home
    /// Assistant). Such collisions are deliberately NOT detected: a shared sanitizer
    /// would couple the filter to the discovery layer, and the impact is bounded —
    /// the state topics and unique ids derive from the raw keys, so only the HA
    /// discovery registration is affected (the last config wins).
    /// </summary>
    private static bool IsValidTopicKey(string topicKey)
    {
        if (topicKey.Length == 0)
        {
            return false;
        }

        foreach (var c in topicKey)
        {
            if (c is '/' or '+' or '#' || IsControlCharacter(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// A C0 control character or DEL — the character class banned in both the
    /// topic_key grammar and the name-override grammar (review N5): they break
    /// MQTT topics, the aligned table, the log lines and HA's display.
    /// </summary>
    private static bool IsControlCharacter(char c) => c < ' ' || c == '\x7f';

    /// <summary>Whether <paramref name="value"/> contains any control character (see <see cref="IsControlCharacter"/>).</summary>
    private static bool ContainsControlCharacter(string value) => value.Any(IsControlCharacter);

    /// <summary>One survivor of the per-sensor stages (toggles → globs → overrides):
    /// the raw sensor + its resolved overrides.</summary>
    /// <param name="Sensor">The raw input sensor (raw key intact — dedup keys off it).</param>
    /// <param name="Resolution">The resolved overrides (folded in by the projection).</param>
    private sealed record Survivor(HardwareSensor Sensor, OverrideResolution Resolution);

    /// <summary>
    /// The resolved override values of one sensor. <see cref="Applied"/> marks whether
    /// ANY override transform applies — untransformed sensors pass through as the
    /// original records (zero-allocation no-op path).
    /// </summary>
    /// <param name="Name">Resolved display name (null: keep the collector's).</param>
    /// <param name="TopicKey">Resolved topic key (null: keep the raw sensor key).</param>
    /// <param name="Value">The (possibly multiplied) reading value.</param>
    /// <param name="Applied">Whether any transform applies.</param>
    private sealed record OverrideResolution(string? Name, string? TopicKey, double Value, bool Applied);
}
