using System.Reflection;
using Cpt.Core.Configuration;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Cpt.Tests.Configuration;

/// <summary>
/// Docs-drift guard for ticket #9 (the config-reference &amp; MQTT-docs ticket): the
/// user-facing config surface is documented in TWO places — <c>config.example.yaml</c>
/// (the annotated full-schema reference the README links to) and the first-run template
/// (<see cref="AppConfigDefaults.DefaultConfigTemplate"/>, written to the default
/// location when no config file exists). The docs make two claims these tests pin:
/// <list type="number">
/// <item><description><b>Coverage</b> ("comments cover every option"): every known key
/// — root sections, section keys, sensor-filter keys, component groups (and their
/// toggle fields), fixed-watt components — is present in BOTH files, and neither file
/// carries an UNKNOWN key (a stale key in the reference would misdocument the product;
/// the loader would only warn "unknown configuration key ... (ignored)" at runtime).
/// <see cref="SchemaDriftTests"/> pins the loader's known-key tables against the option
/// POCOs; these tests extend the chain to the two user-facing files.</description></item>
/// <item><description><b>Defaults</b>: parsing <c>config.example.yaml</c> yields exactly
/// the built-in defaults (<see cref="AppConfigDefaults.Create"/>) — the example's values
/// ARE the documented defaults ("Empty (default) = ...", the README's minimal example,
/// the first-run file).</description></item>
/// </list>
/// A knob added to an options POCO without the matching example/template entry — or a
/// default changed without updating the example — fails here, not in a user's issue
/// report. Deterministic (pure file parsing); no stress needed.
/// </summary>
public class ConfigExampleCoverageTests
{
    // ---- Source-of-truth key set (the loader's tables + the fixed known maps) ----

    /// <summary>
    /// Every config path the loader accepts, as dotted YAML paths (section, section.key,
    /// collector.components.&lt;group&gt;[.&lt;toggle-field&gt;], estimation.fixed_watts.&lt;component&gt;).
    /// Derived from the SAME tables the loader validates against — not hardcoded here —
    /// so the guard tracks the schema by construction.
    /// <para>
    /// Latent trap: the set does NOT model the free-form keys under
    /// <c>collector.sensor_filters.overrides</c> (shape <c>&lt;sensor-key&gt;.&lt;field&gt;</c>,
    /// arbitrary per sensor). Uncommenting an overrides entry in config.example.yaml
    /// would therefore fail the unknown-key direction on a LEGITIMATE edit — extend
    /// this method first.
    /// </para>
    /// <para>
    /// The same applies to the top-level <c>aliases</c> section (ticket #83): its keys
    /// are sensor keys (free-form data, not fixed config option names), so the set
    /// models only the section itself. Uncommenting the alias example in
    /// config.example.yaml would add <c>aliases.&lt;sensor-key&gt;</c> paths the set does
    /// not model — extend this method first (or keep the example commented).
    /// </para>
    /// </summary>
    private static HashSet<string> BuildKnownPaths()
    {
        var known = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (section, keys) in AppConfigLoader.KnownSectionKeys)
        {
            known.Add(section);
            foreach (var key in keys)
            {
                known.Add(section + "." + key);
            }
        }

        foreach (var key in AppConfigLoader.KnownSensorFilterKeys)
        {
            known.Add("collector.sensor_filters." + key);
        }

        foreach (var group in CollectorOptions.DefaultComponentNames)
        {
            known.Add("collector.components." + group);
            // The toggle's fields (today: `enabled`) — derived from the POCO, same
            // snake_case convention the deserializer uses.
            foreach (var field in SnakeCasePropertyNames(typeof(ComponentToggleOptions)))
            {
                known.Add($"collector.components.{group}.{field}");
            }
        }

        foreach (var component in EstimationOptions.DefaultFixedWatts.Keys)
        {
            known.Add("estimation.fixed_watts." + component);
        }

        return known;
    }

    private static string[] SnakeCasePropertyNames(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(property => UnderscoredNamingConvention.Instance.Apply(property.Name))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

    // ---- YAML path extraction (representation model: exact keys, comments ignored) ----

    private static HashSet<string> CollectKeyPaths(YamlNode? node)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        if (node is not YamlMappingNode mapping)
        {
            return paths;
        }

        foreach (var (keyNode, valueNode) in mapping.Children)
        {
            // Mapping keys are scalars in these files; a non-scalar or empty key is
            // malformed for our purpose — fail loudly instead of guessing.
            var key = (keyNode as YamlScalarNode)?.Value
                ?? throw new InvalidDataException("the config file carries a non-scalar or empty mapping key.");
            paths.Add(key);
            foreach (var subPath in CollectKeyPaths(valueNode))
            {
                paths.Add(key + "." + subPath);
            }
        }

        return paths;
    }

    private static HashSet<string> ParseKeyPaths(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        var document = Assert.Single(stream.Documents);
        return CollectKeyPaths(document.RootNode);
    }

    // ---- Locating config.example.yaml from the test binary ----

    private static string FindExampleConfigPath()
    {
        // The test binary lives deep under the repo root (tests/Cpt.Tests/bin/<config>/<tfm>/):
        // walk up to the solution file that marks the root (worktree-safe — a worktree
        // carries the same layout).
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ComputerPowerTracker.slnx")))
            {
                return Path.Combine(directory.FullName, "config.example.yaml");
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            "config.example.yaml not found: no ComputerPowerTracker.slnx marker above the test binary directory.");
    }

    // ---- The pinned doc claims ----

    [Fact]
    public void ConfigExample_CoversEveryKnownOption()
    {
        var examplePath = FindExampleConfigPath();
        Assert.True(File.Exists(examplePath), $"config.example.yaml not found at '{examplePath}'.");

        AssertCoverage(ParseKeyPaths(File.ReadAllText(examplePath)), "config.example.yaml");
    }

    [Fact]
    public void DefaultConfigTemplate_CoversEveryKnownOption()
    {
        AssertCoverage(ParseKeyPaths(AppConfigDefaults.DefaultConfigTemplate), "AppConfigDefaults.DefaultConfigTemplate");
    }

    [Fact]
    public void ConfigExample_ValuesMatchBuiltInDefaults()
    {
        var examplePath = FindExampleConfigPath();
        var yaml = File.ReadAllText(examplePath);

        // The very conventions the production loader uses (AppConfigLoader).
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();
        var parsed = deserializer.Deserialize<AppOptions>(yaml);
        var defaults = AppConfigDefaults.Create();

        // mqtt — every knob, exactly the built-in default the docs claim.
        Assert.Equal(defaults.Mqtt.Enabled, parsed.Mqtt.Enabled);
        Assert.Equal(defaults.Mqtt.Host, parsed.Mqtt.Host);
        Assert.Equal(defaults.Mqtt.Port, parsed.Mqtt.Port);
        Assert.Equal(defaults.Mqtt.User, parsed.Mqtt.User);
        Assert.Equal(defaults.Mqtt.Password, parsed.Mqtt.Password);
        Assert.Equal(defaults.Mqtt.Tls, parsed.Mqtt.Tls);
        Assert.Equal(defaults.Mqtt.CaCertificate, parsed.Mqtt.CaCertificate);
        Assert.Equal(defaults.Mqtt.ClientId, parsed.Mqtt.ClientId);
        Assert.Equal(defaults.Mqtt.DeviceName, parsed.Mqtt.DeviceName);
        Assert.Equal(defaults.Mqtt.TopicPrefix, parsed.Mqtt.TopicPrefix);
        Assert.Equal(defaults.Mqtt.DiscoveryPrefix, parsed.Mqtt.DiscoveryPrefix);
        Assert.Equal(defaults.Mqtt.Qos, parsed.Mqtt.Qos);
        Assert.Equal(defaults.Mqtt.Retain, parsed.Mqtt.Retain);

        // collector — interval, demo flag, component toggles (all groups, all enabled),
        // empty include/exclude/overrides.
        Assert.Equal(defaults.Collector.IntervalSeconds, parsed.Collector.IntervalSeconds);
        Assert.Equal(defaults.Collector.FakeHardware, parsed.Collector.FakeHardware);
        Assert.Equal(
            CollectorOptions.DefaultComponentNames.OrderBy(name => name, StringComparer.Ordinal),
            parsed.Collector.Components.Keys.OrderBy(name => name, StringComparer.Ordinal));
        Assert.All(parsed.Collector.Components.Values, toggle => Assert.True(toggle.Enabled));
        Assert.Empty(parsed.Collector.SensorFilters.Exclude);
        Assert.Empty(parsed.Collector.SensorFilters.Include);
        Assert.Empty(parsed.Collector.SensorFilters.Overrides);

        // estimation — switch, efficiency, the four fixed-watt defaults.
        Assert.Equal(defaults.Estimation.Enabled, parsed.Estimation.Enabled);
        Assert.Equal(defaults.Estimation.VrmEfficiency, parsed.Estimation.VrmEfficiency);
        Assert.Equal(defaults.Estimation.FixedWatts.Count, parsed.Estimation.FixedWatts.Count);
        foreach (var (component, watts) in defaults.Estimation.FixedWatts)
        {
            Assert.True(parsed.Estimation.FixedWatts.ContainsKey(component), $"fixed_watts.{component} missing from the example.");
            Assert.Equal(watts, parsed.Estimation.FixedWatts[component]);
        }

        // aliases (ticket #83) — the example/template carry no aliases; empty is the default.
        Assert.Empty(parsed.Aliases);

        // publish (ticket #88) — the example carries the section WITH the built-in
        // defaults (hardware false / aliases true / calculated true — the default
        // publish set is {aliased hardware} ∪ {calculated}).
        Assert.Equal(defaults.Publish.Hardware, parsed.Publish.Hardware);
        Assert.Equal(defaults.Publish.Aliases, parsed.Publish.Aliases);
        Assert.Equal(defaults.Publish.Calculated, parsed.Publish.Calculated);
        Assert.False(parsed.Publish.Hardware); // the documented default IS the raw-off posture
        Assert.True(parsed.Publish.Aliases);
        Assert.True(parsed.Publish.Calculated);

        // logging.
        Assert.Equal(defaults.Logging.Level, parsed.Logging.Level);
    }

    // ---- Shared coverage assertion (both directions) ----

    private static void AssertCoverage(HashSet<string> paths, string source)
    {
        var known = BuildKnownPaths();

        // Coverage: the file documents EVERY option (the acceptance criterion — no knob
        // may be missing from the user-facing reference).
        var missing = known.Except(paths).OrderBy(path => path, StringComparer.Ordinal).ToList();
        Assert.True(
            missing.Count == 0,
            $"{source} does not cover option(s): {string.Join(", ", missing)}. " +
            "Every known config key must be documented there (and in the other user-facing config file).");

        // Cleanliness: the reference carries NO unknown key — a stale key there would
        // misdocument the product (the loader would ignore it with a warning at runtime).
        var unknown = paths.Except(known).OrderBy(path => path, StringComparer.Ordinal).ToList();
        Assert.True(
            unknown.Count == 0,
            $"{source} carries unknown key(s): {string.Join(", ", unknown)} — they are not part of the config schema " +
            "(the loader ignores them with a warning); remove them from the reference.");
    }
}
