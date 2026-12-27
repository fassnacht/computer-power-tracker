using System.ComponentModel.DataAnnotations;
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
/// and continues with the built-in defaults.</item>
/// <item>Missing keys fall back to the built-in defaults; unknown keys produce a warning,
/// never a fatal error.</item>
/// <item>Broken YAML or invalid values throw <see cref="ConfigFileException"/> naming the file
/// and the problem.</item>
/// </list>
/// </summary>
public sealed class AppConfigLoader
{
    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    /// <summary>Known top-level sections and their known keys (YAML names, snake_case).</summary>
    private static readonly Dictionary<string, string[]> KnownSectionKeys = new(StringComparer.Ordinal)
    {
        ["mqtt"] = ["host", "port", "user", "password", "tls", "client_id", "topic_prefix", "discovery_prefix", "qos", "retain"],
        ["collector"] = ["interval_seconds", "fake_hardware", "components", "sensor_filters"],
        ["estimation"] = ["enabled", "vrm_efficiency", "fixed_watts"],
        ["logging"] = ["level"],
    };

    private static readonly string[] KnownSensorFilterKeys = ["exclude", "include", "overrides"];

    /// <summary>
    /// Loads, normalizes and validates the configuration.
    /// </summary>
    /// <exception cref="ConfigFileException">
    /// The config path is invalid, an explicitly requested file is missing or unreadable,
    /// the YAML is broken, or the values fail validation.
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

        Normalize(parsed);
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

        try
        {
            var directory = Path.GetDirectoryName(configPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(configPath, AppConfigDefaults.DefaultConfigTemplate);
            created = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not fatal: the app can run fine with the built-in defaults.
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
            warnings.Add($"config file '{configPath}' contains {stream.Documents.Count} YAML documents; only the first one is used.");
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
    /// (e.g. <c>mqtt:</c> with no body) with the built-in defaults, and fills in
    /// default entries for missing component groups and fixed-watt components.
    /// </summary>
    private static void Normalize(AppOptions options)
    {
        options.Mqtt ??= new MqttOptions();
        options.Collector ??= new CollectorOptions();
        options.Estimation ??= new EstimationOptions();
        options.Logging ??= new LoggingOptions();

        var collector = options.Collector;
        if (collector.Components is null)
        {
            collector.Components = CollectorOptions.CreateDefaultComponents();
        }
        else
        {
            foreach (var key in collector.Components.Keys.ToList())
            {
                if (collector.Components[key] is null)
                {
                    collector.Components[key] = new ComponentToggleOptions();
                }
            }

            foreach (var name in CollectorOptions.DefaultComponentNames)
            {
                collector.Components.TryAdd(name, new ComponentToggleOptions());
            }
        }

        var filters = collector.SensorFilters ??= new SensorFilterOptions();
        filters.Exclude ??= [];
        filters.Include ??= [];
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

        if (options.Estimation.FixedWatts is null)
        {
            options.Estimation.FixedWatts = EstimationOptions.CreateDefaultFixedWatts();
        }
        else
        {
            foreach (var (name, watts) in EstimationOptions.DefaultFixedWatts)
            {
                options.Estimation.FixedWatts.TryAdd(name, watts);
            }
        }
    }

    /// <summary>
    /// Walks the raw YAML structure and reports keys outside the known schema as warnings.
    /// Unknown keys are ignored by the deserializer; this only surfaces them to the user.
    /// Covers section keys, collector.sensor_filters keys and the top-level section names
    /// (dynamic maps such as component group names and fixed_watts entries are not checked).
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

        foreach (var section in new object[] { options.Mqtt, options.Collector, options.Estimation, options.Logging })
        {
            var context = new ValidationContext(section);
            var results = new List<ValidationResult>();
            Validator.TryValidateObject(section, context, results, validateAllProperties: true);
            errors.AddRange(results.Select(result => result.ErrorMessage ?? "invalid value"));
        }

        return errors;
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
        var problem = ex.Message;
        if (ex.InnerException is not null)
        {
            problem += $" ({ex.InnerException.Message})";
        }

        if (ex is YamlException yamlException && yamlException.Start.Index > 0)
        {
            problem += $" at line {yamlException.Start.Line}, column {yamlException.Start.Column}";
        }

        return problem;
    }
}
