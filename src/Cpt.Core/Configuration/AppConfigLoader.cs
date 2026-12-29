using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Cpt.Core.Configuration;

/// <summary>
/// Loads the YAML configuration file with the following behaviour:
/// <list type="bullet">
/// <item>Path resolution: <c>--config</c> &gt; <c>CPT_CONFIG_PATH</c> &gt; default home-folder path
/// (see <see cref="ConfigPaths"/>).</item>
/// <item>First run without a file at the default location: writes the default template there
/// (owner-only permissions on Unix) and continues with the built-in defaults.</item>
/// <item>Missing keys fall back to the built-in defaults; unknown keys produce a warning,
/// never a fatal error.</item>
/// <item>Broken YAML or invalid values throw <see cref="ConfigFileException"/> naming the file
/// and the problem (raw config values are never echoed).</item>
/// </list>
/// </summary>
public sealed class AppConfigLoader
{
    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    /// <summary>Known top-level sections and their known keys (YAML names, snake_case).</summary>
    internal static readonly Dictionary<string, string[]> KnownSectionKeys = new(StringComparer.Ordinal)
    {
        ["mqtt"] = ["enabled", "host", "port", "user", "password", "tls", "ca_certificate", "client_id", "device_name", "topic_prefix", "discovery_prefix", "qos", "retain"],
        ["collector"] = ["interval_seconds", "fake_hardware", "components", "sensor_filters"],
        ["estimation"] = ["enabled", "vrm_efficiency", "fixed_watts"],
        // Ticket #83: a free-form map section — its keys are sensor keys (data), not fixed
        // config option names, so it has no known sub-keys. The contents are validated by
        // the alias rules (1:1, allowed parts), not by the known-key tables.
        ["aliases"] = [],
        // Ticket #88: the publish defaults — three booleans (no free-form data here, so
        // the known-key table governs; an unknown key gets the standard warning).
        ["publish"] = ["hardware", "aliases", "calculated"],
        ["logging"] = ["level"],
    };

    internal static readonly string[] KnownSensorFilterKeys = ["exclude", "include", "overrides"];

    /// <summary>
    /// Loads, normalizes and validates the configuration.
    /// </summary>
    /// <exception cref="ConfigFileException">
    /// The config path is invalid, an explicitly requested file is missing or unreadable,
    /// the YAML is broken (or contains multiple documents), or the values fail validation.
    /// </exception>
    public AppConfigLoadResult Load(AppConfigLoaderOptions? options = null)
    {
        options ??= new AppConfigLoaderOptions();

        var configPath = ConfigPaths.ResolveConfigPath(options);
        var fullPath = GetFullPath(configPath);
        var defaultFullPath = GetFullPath(ConfigPaths.GetDefaultConfigPath(options.HomeDirectory));
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (!File.Exists(configPath))
        {
            // First run: write the default template to the default location and continue
            // with the built-in defaults. An explicitly requested file must exist.
            if (string.Equals(fullPath, defaultFullPath, pathComparison))
            {
                return WriteDefaultConfigFile(configPath);
            }

            throw ConfigFileException.FileNotFound(configPath);
        }

        string yaml;
        try
        {
            yaml = File.ReadAllText(configPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw ConfigFileException.Unreadable(configPath, ex);
        }

        var warnings = new List<string>();
        var rootNode = ParseRootNode(yaml, configPath, warnings);

        AppOptions parsed;
        if (rootNode is null)
        {
            // Empty file (no documents or comments only): everything stays at the defaults.
            parsed = new AppOptions();
        }
        else
        {
            parsed = Deserialize(yaml, configPath) ?? new AppOptions();
        }

        Normalize(parsed, warnings);
        CollectUnknownKeyWarnings(rootNode, warnings);

        var validationErrors = Validate(parsed);
        if (validationErrors.Count > 0)
        {
            throw ConfigFileException.ValidationFailed(configPath, validationErrors);
        }

        return new AppConfigLoadResult
        {
            Options = parsed,
            ConfigPath = configPath,
            DefaultFileCreated = false,
            Warnings = warnings,
        };
    }

    private static AppConfigLoadResult WriteDefaultConfigFile(string configPath)
    {
        var warnings = new List<string>();
        var created = false;
        var directory = Path.GetDirectoryName(configPath);
        var tempPath = Path.Combine(directory ?? ".", Path.GetRandomFileName());

        try
        {
            if (!string.IsNullOrEmpty(directory))
            {
                var directoryCreated = !Directory.Exists(directory);
                Directory.CreateDirectory(directory);
                if (directoryCreated && !OperatingSystem.IsWindows())
                {
                    // 700: only the owner may access the config directory; it will hold
                    // MQTT credentials from phase 2 on. (Unix-only — on Windows the file
                    // inherits the user-profile ACLs of the home folder.)
                    new DirectoryInfo(directory).UnixFileMode =
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                }
            }

            // Write via a temp file and move it into place so that readers never observe a
            // partial/truncated file and concurrent first-runs cannot corrupt each other.
            // On Unix the file gets 600 (owner read/write only) before it becomes visible
            // at the final path; on Windows it inherits the user-profile ACLs.
            File.WriteAllText(tempPath, AppConfigDefaults.DefaultConfigTemplate);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            File.Move(tempPath, configPath, overwrite: true);
            created = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDeleteTempFile(tempPath);
            warnings.Add($"could not write default config file '{configPath}': {ex.Message} (continuing with built-in defaults)");
        }

        return new AppConfigLoadResult
        {
            Options = AppConfigDefaults.Create(),
            ConfigPath = configPath,
            DefaultFileCreated = created,
            Warnings = warnings,
        };
    }

    private static void TryDeleteTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch (IOException)
        {
            // Best effort: never fail because cleaning up the temp file failed.
        }
    }

    private static YamlNode? ParseRootNode(string yaml, string configPath, List<string> warnings)
    {
        YamlStream stream;
        try
        {
            stream = new YamlStream();
            stream.Load(new StringReader(yaml));
        }
        catch (Exception ex) when (ex is YamlException or ArgumentException)
        {
            throw ConfigFileException.ParseError(configPath, DescribeProblem(ex), ex);
        }

        if (stream.Documents.Count == 0)
        {
            warnings.Add($"config file '{configPath}' is empty; using built-in defaults.");
            return null;
        }

        if (stream.Documents.Count > 1)
        {
            // The typed deserializer would die on the second document with a confusing
            // error, so fail here with a clear, actionable message instead.
            throw ConfigFileException.ParseError(
                configPath,
                "multiple YAML documents are not supported; use a single document");
        }

        var rootNode = stream.Documents[0].RootNode;
        if (rootNode is null)
        {
            warnings.Add($"config file '{configPath}' is empty; using built-in defaults.");
        }

        return rootNode;
    }

    private static AppOptions? Deserialize(string yaml, string configPath)
    {
        try
        {
            return Deserializer.Deserialize<AppOptions>(yaml);
        }
        catch (YamlException ex)
        {
            throw ConfigFileException.ParseError(configPath, DescribeProblem(ex), ex);
        }
    }

    /// <summary>
    /// Replaces nulls that YamlDotNet may assign for explicit empty YAML values
    /// (e.g. <c>mqtt:</c> with no body) with the built-in defaults, normalizes the
    /// case of component group and fixed-watt keys, drops keys outside the known
    /// fixed sets (with a warning) and fills in default entries for missing
    /// component groups and fixed-watt components.
    /// </summary>
    private static void Normalize(AppOptions options, List<string> warnings)
    {
        options.Mqtt ??= new MqttOptions();
        options.Collector ??= new CollectorOptions();
        options.Estimation ??= new EstimationOptions();
        // Ticket #83: `aliases:` with an empty body deserializes to null — treat it as
        // "no aliases configured" (empty map). Keys and part names are matched exactly
        // (case-sensitive), so there is nothing to normalize beyond the null replacement.
        options.Aliases ??= new Dictionary<string, string>(StringComparer.Ordinal);
        // Ticket #88: `publish:` with an empty body deserializes to null — treat it as
        // "the built-in publish defaults" (the three booleans keep their POCO defaults;
        // the individual keys need no normalization — YAML booleans bind directly).
        options.Publish ??= new PublishOptions();
        options.Logging ??= new LoggingOptions();

        var collector = options.Collector;

        // Component groups: known fixed set — normalize key case (so "CPU" and "cpu"
        // are the same group), warn about and drop unknown groups, then merge defaults.
        var components = collector.Components ?? new Dictionary<string, ComponentToggleOptions>();
        var normalizedComponents = new Dictionary<string, ComponentToggleOptions>(StringComparer.Ordinal);
        foreach (var (key, value) in components)
        {
            var normalizedKey = key.ToLowerInvariant();
            if (!CollectorOptions.DefaultComponentNames.Contains(normalizedKey))
            {
                warnings.Add($"unknown configuration key 'collector.components.{key}' (ignored)");
                continue;
            }

            normalizedComponents[normalizedKey] = value ?? new ComponentToggleOptions();
        }

        foreach (var name in CollectorOptions.DefaultComponentNames)
        {
            normalizedComponents.TryAdd(name, new ComponentToggleOptions());
        }

        collector.Components = normalizedComponents;

        var filters = collector.SensorFilters ??= new SensorFilterOptions();
        filters.Exclude ??= [];
        filters.Include ??= [];
        // Ticket #45 (power-only cut): the `types` axis is gone — every collected sensor
        // is power. A config that still carries `types:` gets the loader's existing
        // "unknown configuration key 'collector.sensor_filters.types' (ignored)" warning
        // and is dropped — the stale key is inert, never fatal.
        if (filters.Overrides is null)
        {
            filters.Overrides = new Dictionary<string, SensorOverrideOptions>();
        }
        else
        {
            foreach (var key in filters.Overrides.Keys.ToList())
            {
                if (filters.Overrides[key] is null)
                {
                    filters.Overrides[key] = new SensorOverrideOptions();
                }
            }
        }

        // Fixed watts: known fixed set — same treatment as the component groups.
        var fixedWatts = options.Estimation.FixedWatts ?? new Dictionary<string, double>();
        var normalizedFixedWatts = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (key, value) in fixedWatts)
        {
            var normalizedKey = key.ToLowerInvariant();
            if (!EstimationOptions.DefaultFixedWatts.ContainsKey(normalizedKey))
            {
                warnings.Add($"unknown configuration key 'estimation.fixed_watts.{key}' (ignored)");
                continue;
            }

            normalizedFixedWatts[normalizedKey] = value;
        }

        foreach (var (name, watts) in EstimationOptions.DefaultFixedWatts)
        {
            normalizedFixedWatts.TryAdd(name, watts);
        }

        options.Estimation.FixedWatts = normalizedFixedWatts;
    }

    /// <summary>
    /// Walks the raw YAML structure and reports keys outside the known schema as warnings.
    /// Unknown keys are ignored by the deserializer; this only surfaces them to the user.
    /// Covers section keys, collector.sensor_filters keys and the top-level section names
    /// (the contents of the component/fixed-watt maps are checked during normalization).
    /// Free-form map sections (no known sub-keys — ticket #83: <c>aliases</c>) are skipped:
    /// their children are sensor keys (data), validated by the alias rules, not option names.
    /// </summary>
    private static void CollectUnknownKeyWarnings(YamlNode? rootNode, List<string> warnings)
    {
        if (rootNode is not YamlMappingNode rootMapping)
        {
            // Not a mapping (e.g. a sequence or scalar root): the typed deserialization
            // will fail with a parse error, so there is nothing to warn about here.
            return;
        }

        foreach (var (keyNode, valueNode) in rootMapping.Children)
        {
            if (keyNode is not YamlScalarNode keyScalar || keyScalar.Value is not { } sectionKey)
            {
                continue;
            }

            if (!KnownSectionKeys.TryGetValue(sectionKey, out var knownKeys))
            {
                warnings.Add($"unknown configuration key '{sectionKey}' (ignored)");
                continue;
            }

            if (valueNode is not YamlMappingNode sectionMapping)
            {
                continue;
            }

            // Ticket #83: free-form map sections (no known sub-keys) — e.g. `aliases`, whose
            // keys are sensor keys (data), not fixed config option names. The unknown-key
            // warning does not apply to their children; the alias rules validate the contents.
            if (knownKeys.Length == 0)
            {
                continue;
            }

            foreach (var (childKeyNode, childValueNode) in sectionMapping.Children)
            {
                if (childKeyNode is not YamlScalarNode childKeyScalar || childKeyScalar.Value is not { } childKey)
                {
                    continue;
                }

                if (knownKeys.Contains(childKey))
                {
                    if (sectionKey == "collector" && childKey == "sensor_filters" && childValueNode is YamlMappingNode filterMapping)
                    {
                        foreach (var (filterKeyNode, _) in filterMapping.Children)
                        {
                            if (filterKeyNode is YamlScalarNode filterKeyScalar && filterKeyScalar.Value is { } filterKey
                                && !KnownSensorFilterKeys.Contains(filterKey))
                            {
                                warnings.Add($"unknown configuration key 'collector.sensor_filters.{filterKey}' (ignored)");
                            }
                        }
                    }
                }
                else
                {
                    warnings.Add($"unknown configuration key '{sectionKey}.{childKey}' (ignored)");
                }
            }
        }
    }

    private static List<string> Validate(AppOptions options)
    {
        var errors = new List<string>();

        // Ticket #88: the publish section joins the DataAnnotations loop — today its
        // three keys are plain booleans (nothing to validate), but the section stays in
        // the validated set so a future constraint on any of them is enforced like the
        // other sections'.
        foreach (var section in new object[] { options.Mqtt, options.Collector, options.Estimation, options.Publish, options.Logging })
        {
            ValidateObject(section, errors);
        }

        // DataAnnotations validation does not recurse into nested objects, so the
        // sensor filter structures are validated explicitly.
        ValidateObject(options.Collector.SensorFilters, errors);
        foreach (var sensorOverride in options.Collector.SensorFilters.Overrides.Values)
        {
            ValidateObject(sensorOverride, errors);
        }

        // Ticket #83: the alias map's rules (allowed part names, 1:1 mapping) are
        // cross-entry structural rules that DataAnnotations cannot express, so they
        // are validated explicitly.
        ValidateAliases(options.Aliases, errors);

        return errors;
    }

    /// <summary>
    /// Ticket #83: validates the sensor alias map (YAML section <c>aliases</c>) against
    /// the 1:1 rules — an unknown target part name and a part mapped by more than one
    /// sensor key are config errors. Each message names the offending key/part and the
    /// violated rule (precision bar #67). Key shape and key presence on this machine are
    /// deliberately NOT checked here (runtime data conditions — #85/#87); a sensor key
    /// mapped twice never reaches this method (the YAML parser rejects duplicate mapping
    /// keys as a parse error).
    /// </summary>
    private static void ValidateAliases(Dictionary<string, string> aliases, List<string> errors)
    {
        // Allowed part names: every target must be one of the fixed formula parts.
        foreach (var (key, part) in aliases.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            // Ticket #85 (carry-over from the #83 review): a null/empty part value —
            // e.g. a YAML key with no value — fails closed, but "unknown part ''" is
            // cryptic next to the #67 wording standard: name the actual defect (no
            // part value at all) instead.
            if (string.IsNullOrEmpty(part))
            {
                errors.Add(
                    $"aliases key '{key}' maps to no part value — " +
                    $"expected one of: {string.Join(", ", SensorAliases.KnownParts)}.");
                continue;
            }

            if (!SensorAliases.KnownParts.Contains(part))
            {
                errors.Add(
                    $"aliases key '{key}' maps to unknown part '{part}' — " +
                    $"allowed parts: {string.Join(", ", SensorAliases.KnownParts)}.");
            }
        }

        // One part ← one key: no summing. A part mapped by more than one sensor key
        // violates the 1:1 rule — the user picks the one sensor that represents the part.
        // Null/empty part values are reported as "no part value" above — they are not
        // parts, so they never take part in the 1:1 grouping (no cryptic "part ''").
        foreach (var group in aliases
                     .Where(pair => !string.IsNullOrEmpty(pair.Value))
                     .GroupBy(pair => pair.Value, StringComparer.Ordinal)
                     .Where(group => group.Count() > 1)
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var keys = string.Join(
                ", ",
                group.Select(pair => pair.Key).OrderBy(key => key, StringComparer.Ordinal).Select(key => $"'{key}'"));
            errors.Add(
                $"aliases part '{group.Key}' is mapped by more than one sensor key ({keys}) — " +
                "each part takes at most one sensor (no summing).");
        }
    }

    private static void ValidateObject(object instance, List<string> errors)
    {
        var context = new ValidationContext(instance);
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(instance, context, results, validateAllProperties: true);
        errors.AddRange(results.Select(result => result.ErrorMessage ?? "invalid value"));
    }

    private static string GetFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw ConfigFileException.InvalidPath(path, ex);
        }
    }

    private static string DescribeProblem(Exception ex)
    {
        // YamlDotNet quotes the offending scalar in parse/conversion errors (single or
        // double quotes). Never echo raw config values into the message: stderr ends up
        // in journald/CI logs and config files will hold credentials from phase 2 on.
        var problem = ex.InnerException is { } inner && !string.IsNullOrWhiteSpace(inner.Message)
            ? Sanitize(inner.Message)
            : Sanitize(ex.Message);

        if (ex is YamlException yamlException && yamlException.Start.Index > 0)
        {
            problem += $" at line {yamlException.Start.Line}, column {yamlException.Start.Column}";
        }

        return problem;
    }

    private static string Sanitize(string message) =>
        Regex.Replace(message, "'[^']*'|\"[^\"]*\"", match =>
        {
            var quoted = match.Value;
            var content = quoted[1..^1];

            // Only redact segments that look like config values (contain letters or
            // digits). Pure punctuation (e.g. the ',' or '}' inside syntax-error
            // messages) is kept so that parse errors stay actionable.
            return content.Any(char.IsLetterOrDigit) ? "'<redacted>'" : quoted;
        });
}
