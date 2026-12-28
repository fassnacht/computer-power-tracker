using Cpt.Core.Configuration;
using Cpt.Core.Filtering;
using Cpt.Core.Sensors;
using Cpt.Tests.Sampling;

namespace Cpt.Tests.Filtering;

/// <summary>
/// The sensor filter pipeline (ticket #6): pure, table-driven unit tests for
/// <see cref="FilterService"/> — the five stages (component toggles → sensor-type
/// allow-list → include/exclude globs → per-sensor overrides → default dedup rules),
/// the resolved topic-key collision guard, the diagnostic contract (levels + condition
/// keys) and the purity guarantees. No broker, no host — the pipeline is a pure function
/// of (sensors, config). The DEFAULT posture is power-only (maintainer decision):
/// tests exercising ANOTHER axis with non-power sensors use
/// <see cref="UnrestrictedTypes"/> so the default never masks the axis under test.
/// </summary>
public class FilterServiceTests
{
    private static readonly HardwareSensor CpuPower =
        SamplingTestDoubles.Sensor("cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 62.5, "CPU Package Power");

    private static readonly HardwareSensor CpuTemp =
        SamplingTestDoubles.Sensor("cpu-0.tmp0", ComponentGroup.Cpu, SensorType.Temperature, 55.0, "CPU Temp");

    private static readonly HardwareSensor GpuPower =
        SamplingTestDoubles.Sensor("gpu-0.core_power", ComponentGroup.Gpu, SensorType.Power, 45.0, "GPU Core Power");

    private static readonly HardwareSensor GpuTemp =
        SamplingTestDoubles.Sensor("gpu-0.core_temp", ComponentGroup.Gpu, SensorType.Temperature, 48.0, "GPU Temp");

    private static HardwareSensor Sensor(string key, ComponentGroup component, SensorType type, double value = 1.0, string? name = null) =>
        SamplingTestDoubles.Sensor(key, component, type, value, name);

    private static CollectorOptions Options(Action<CollectorOptions>? configure = null)
    {
        var options = new CollectorOptions();
        configure?.Invoke(options);
        return options;
    }

    private static CollectorOptions WithToggles(params (string Group, bool Enabled)[] toggles) =>
        Options(o =>
        {
            foreach (var (group, enabled) in toggles)
            {
                o.Components[group].Enabled = enabled;
            }
        });

    private static CollectorOptions WithFilters(Action<SensorFilterOptions> configure) =>
        Options(o => configure(o.SensorFilters));

    /// <summary>
    /// Options with NO type filtering (the explicit-empty-`types` semantics: empty list
    /// = unrestricted). Tests that exercise another axis (toggles, patterns, overrides,
    /// dedup) with non-power sensors use this so the power-only DEFAULT never masks the
    /// axis under test.
    /// </summary>
    private static CollectorOptions UnrestrictedTypes(Action<SensorFilterOptions>? configure = null)
    {
        var options = new CollectorOptions();
        options.SensorFilters.Types.Clear(); // explicit empty list = no type filtering
        configure?.Invoke(options.SensorFilters);
        return options;
    }

    private static SensorOverrideOptions Override(
        bool? enabled = null,
        string? topicKey = null,
        string? name = null,
        double? multiplier = null) => new()
        {
            Enabled = enabled,
            TopicKey = topicKey,
            Name = name,
            Multiplier = multiplier,
        };

    // ---------------------------------------------------------------------
    // The default posture (maintainer decision: power-only) + purity
    // ---------------------------------------------------------------------

    [Fact]
    public void DefaultConfig_PowerOnlyPosture_OptInEverythingElse()
    {
        // Maintainer decision (ticket #6 follow-up, recorded with the commit): the
        // product is power telemetry — a config without `types` publishes Power-type
        // sensors ONLY; temperature/fan/voltage are opt-in. The untouched-instance
        // pass-through shape still holds for the survivors.
        var fan = Sensor("fans-0.fan1", ComponentGroup.Fans, SensorType.Fan, 1200, "Fan 1");
        var voltage = Sensor("voltages-0.v12", ComponentGroup.Voltages, SensorType.Voltage, 12.1, "+12V");
        var input = new List<HardwareSensor> { CpuPower, CpuTemp, fan, voltage };

        var result = FilterService.Filter(input, new CollectorOptions());

        Assert.Same(CpuPower, Assert.Single(result.Sensors));
        Assert.Empty(result.Diagnostics); // a configured drop is not a diagnostic
    }

    [Fact]
    public void DefaultConfig_DedupStillApplies()
    {
        // The power-only default does not touch the dedup rules: rule D1 still
        // suppresses the motherboard CPU-power channel (all inputs are power type).
        var input = new List<HardwareSensor>
        {
            CpuPower,
            Sensor("motherboard-0.power1", ComponentGroup.Motherboard, SensorType.Power, 40.0, "CPU Power"),
        };

        var result = FilterService.Filter(input, new CollectorOptions());

        Assert.Equal(new[] { "cpu-0.package_power0" }, result.Sensors.Select(s => s.Key));
        Assert.Single(result.Diagnostics, d => d.Level == FilterDiagnosticLevel.Debug);
    }

    [Fact]
    public void Purity_InputsAndConfigNotMutated_TransformsProduceNewInstances()
    {
        var cpuPower = Sensor("cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 62.5, "CPU Package Power");
        var input = new List<HardwareSensor>
        {
            cpuPower,
            Sensor("motherboard-0.power1", ComponentGroup.Motherboard, SensorType.Power, 40.0, "MB Power"),
        };
        var options = WithFilters(f => f.Overrides["cpu-0.package_power0"] = Override(name: "  Calibrated  ", multiplier: 2.0));

        var result = FilterService.Filter(input, options);

        // The input list is untouched (same instances, same order).
        Assert.Equal(2, input.Count);
        Assert.Same(cpuPower, input[0]);
        Assert.Equal("CPU Package Power", cpuPower.Name);
        Assert.Equal(62.5, cpuPower.Value);

        // The config is untouched (the pipeline only reads it).
        Assert.Single(options.SensorFilters.Overrides);
        Assert.Equal("  Calibrated  ", options.SensorFilters.Overrides["cpu-0.package_power0"].Name);

        // The transform produces a NEW instance; the untransformed sensor passes through
        // as the original record.
        var transformed = result.Sensors[0];
        Assert.NotSame(cpuPower, transformed);
        Assert.Equal("Calibrated", transformed.Name);
        Assert.Equal(125.0, transformed.Value);
        Assert.Same(input[1], result.Sensors[1]);
    }

    [Fact]
    public void Deterministic_SameInputSameOutput_SameDiagnostics()
    {
        var input = new List<HardwareSensor>
        {
            CpuPower,
            Sensor("motherboard-0.power1", ComponentGroup.Motherboard, SensorType.Power, 40.0, "CPU Power"),
        };
        var options = WithFilters(f => f.Exclude.Add("gpu-*"));

        var first = FilterService.Filter(input, options);
        var second = FilterService.Filter(input, options);

        Assert.Equal(
            first.Sensors.Select(s => (s.Key, s.Value, s.Name)),
            second.Sensors.Select(s => (s.Key, s.Value, s.Name)));
        Assert.Equal(
            first.Diagnostics.Select(d => (d.Level, d.ConditionKey, d.Message)),
            second.Diagnostics.Select(d => (d.Level, d.ConditionKey, d.Message)));
    }

    [Fact]
    public void Order_InputOrderIsPreserved()
    {
        var input = new List<HardwareSensor>
        {
            Sensor("fans-0.fan1", ComponentGroup.Fans, SensorType.Fan, 1200, "Fan 1"),
            CpuPower,
            Sensor("voltages-0.v12", ComponentGroup.Voltages, SensorType.Voltage, 12.1, "+12V"),
            GpuTemp,
        };
        var options = UnrestrictedTypes(f => f.Exclude.Add("gpu-*")); // drops only the last sensor

        var result = FilterService.Filter(input, options);

        Assert.Equal(
            new[] { "fans-0.fan1", "cpu-0.package_power0", "voltages-0.v12" },
            result.Sensors.Select(s => s.Key));
    }

    [Fact]
    public void NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => FilterService.Filter(null!, new CollectorOptions()));
        Assert.Throws<ArgumentNullException>(() => FilterService.Filter([CpuPower], null!));
    }

    // ---------------------------------------------------------------------
    // Stage 1 — component-group toggles
    // ---------------------------------------------------------------------

    [Fact]
    public void DisabledGroup_DropsItsSensors()
    {
        var input = new List<HardwareSensor> { CpuPower, GpuPower };

        var result = FilterService.Filter(input, WithToggles(("gpu", false)));

        Assert.Equal(new[] { "cpu-0.package_power0" }, result.Sensors.Select(s => s.Key));
        Assert.Empty(result.Diagnostics); // a configured drop is not a diagnostic
    }

    [Fact]
    public void DisabledGroup_ToggleIsAbsolute_NoOverrideResurrects()
    {
        // Stage 1 runs BEFORE the overrides: `enabled: true` cannot resurrect a
        // toggle-dropped sensor. The override key still matches a RAW sensor, so it is
        // NOT reported as unknown (the drop is configured behavior).
        var input = new List<HardwareSensor> { CpuPower, GpuPower };
        var options = WithToggles(("gpu", false));
        options.SensorFilters.Overrides["gpu-0.core_power"] = Override(enabled: true);

        var result = FilterService.Filter(input, options);

        Assert.Equal(new[] { "cpu-0.package_power0" }, result.Sensors.Select(s => s.Key));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void MissingGroupToggle_DefaultsToEnabled()
    {
        // Mirrors the collectors' level-1 semantics: a group missing from the config map
        // is enabled (only an explicit `enabled: false` drops).
        var options = Options(o => o.Components.Remove("gpu"));

        var result = FilterService.Filter([CpuPower, GpuPower], options);

        Assert.Equal(2, result.Sensors.Count);
    }

    [Fact]
    public void NoneComponent_PassesThroughTheToggleStage()
    {
        // ComponentGroup.None (a collector bug) has no toggle — the filter lets it
        // through; the downstream guards (payload builder, table formatter) handle it
        // exactly as before the filter existed.
        var broken = Sensor("x-0.y", ComponentGroup.None, SensorType.Power, 1.0, "Broken");

        var result = FilterService.Filter([broken], WithToggles(("cpu", false)));

        Assert.Same(broken, Assert.Single(result.Sensors));
    }

    // ---------------------------------------------------------------------
    // Stage 2 — sensor-type allow-list (maintainer decision: power-only default)
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("temperature")]
    [InlineData("TEMPERATURE")]
    [InlineData("  Temperature  ")]
    public void Types_NamesMatchCaseInsensitivelyAndAreTrimmed(string name)
    {
        var options = UnrestrictedTypes(f => f.Types.Add(name));

        var result = FilterService.Filter([CpuPower, CpuTemp], options);

        // The temperature sensor passes the allow-list; the power sensor does not.
        Assert.Equal(new[] { "cpu-0.tmp0" }, result.Sensors.Select(s => s.Key));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void Types_ExplicitEmptyList_IsUnrestricted()
    {
        // The documented empty-list semantics: consistent with the empty include/
        // exclude lists — an explicit empty `types` list means NO type filtering
        // (all types pass). This is the opt-out from the power-only default.
        var options = UnrestrictedTypes();

        var result = FilterService.Filter([CpuPower, CpuTemp, GpuPower], options);

        Assert.Equal(3, result.Sensors.Count);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void Types_NullFallsBackToTheDefaultPosture()
    {
        // `types` present but null (an empty YAML value — the loader normalizes it to
        // the default too) / unset: the default posture (Power only) — never
        // "unrestricted" and never fatal.
        var options = WithFilters(f => f.Types = null!);

        var result = FilterService.Filter([CpuPower, CpuTemp], options);

        Assert.Equal(new[] { "cpu-0.package_power0" }, result.Sensors.Select(s => s.Key));
        Assert.Empty(result.Diagnostics);
    }

    [Theory]
    [InlineData("bogus")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1")]      // numeric strings are not type names
    [InlineData("watts")]
    public void Types_InvalidName_WarnsAndIsIgnored(string name)
    {
        // The established tolerance posture: "power" + one invalid name → power still
        // passes, the invalid entry is warned about and ignored — never fatal.
        var options = UnrestrictedTypes(f =>
        {
            f.Types.Add("power");
            f.Types.Add(name);
        });

        var result = FilterService.Filter([CpuPower, CpuTemp], options);

        Assert.Equal(new[] { "cpu-0.package_power0" }, result.Sensors.Select(s => s.Key));
        var diagnostic = Assert.Single(result.Diagnostics, d => d.Level == FilterDiagnosticLevel.Warning);
        Assert.Equal("filter:types-invalid-name:" + name.Trim(), diagnostic.ConditionKey);
        Assert.Contains("unrecognized type name", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("Power, Temperature, Fan, Voltage", diagnostic.Message, StringComparison.Ordinal); // the valid names
    }

    [Fact]
    public void Types_AllNamesInvalid_FallsBackToTheDefaultPosture()
    {
        // A list that configures names but validates to NONE must not silently become
        // unrestricted (the dangerous direction for a power-only product) — it falls
        // back to the default posture; the invalid names are still warned about.
        var options = UnrestrictedTypes(f =>
        {
            f.Types.Add("bogus");
            f.Types.Add("nonsense");
        });

        var result = FilterService.Filter([CpuPower, CpuTemp], options);

        Assert.Equal(new[] { "cpu-0.package_power0" }, result.Sensors.Select(s => s.Key));
        Assert.Equal(2, result.Diagnostics.Count(d => d.Level == FilterDiagnosticLevel.Warning));
    }

    [Fact]
    public void Types_EnabledTrueResurrectsATypeExcludedSensor()
    {
        // Consistent with the pattern stage: the provisional verdict — `enabled: true`
        // re-admits a type-excluded sensor. (Toggles stay absolute — see
        // DisabledGroup_ToggleIsAbsolute_NoOverrideResurrects.)
        var options = WithFilters(f => f.Overrides["cpu-0.tmp0"] = Override(enabled: true)); // default [power]

        var result = FilterService.Filter([CpuPower, CpuTemp], options);

        Assert.Equal(2, result.Sensors.Count);
    }

    [Fact]
    public void Types_AndGlobs_AreConjunctive()
    {
        // Stage placement (component → type → pattern → per-sensor → dedup): the stages
        // AND together. A GPU POWER sensor passes the type stage but is dropped by the
        // pattern stage; a CPU TEMPERATURE sensor passes the pattern stage but is
        // dropped by the type stage (default allow-list [power]).
        var options = WithFilters(f => f.Exclude.Add("gpu-*"));

        var result = FilterService.Filter([CpuPower, CpuTemp, GpuPower], options);

        Assert.Equal(new[] { "cpu-0.package_power0" }, result.Sensors.Select(s => s.Key));
    }

    // ---------------------------------------------------------------------
    // Stage 3 — include/exclude globs
    // ---------------------------------------------------------------------

    [Fact]
    public void Exclude_DropsMatchingKeys()
    {
        var input = new List<HardwareSensor> { CpuPower, GpuPower };
        var options = WithFilters(f => f.Exclude.Add("gpu-*"));

        var result = FilterService.Filter(input, options);

        Assert.Equal(new[] { "cpu-0.package_power0" }, result.Sensors.Select(s => s.Key));
    }

    [Fact]
    public void Include_NonEmptyListIsAWhitelist()
    {
        // A non-empty include list drops every sensor matching NO include pattern —
        // even without any exclude match.
        var input = new List<HardwareSensor> { CpuPower, GpuTemp, CpuTemp };
        var options = UnrestrictedTypes(f => f.Include.Add("cpu-0.tmp0"));

        var result = FilterService.Filter(input, options);

        Assert.Equal(new[] { "cpu-0.tmp0" }, result.Sensors.Select(s => s.Key));
    }

    [Fact]
    public void Include_BeatsExclude_OnDualMatch()
    {
        var input = new List<HardwareSensor> { CpuPower, CpuTemp };
        var options = UnrestrictedTypes(f =>
        {
            f.Include.Add("cpu-0.package_power0");
            f.Exclude.Add("cpu-*"); // would drop everything in the cpu group
        });

        var result = FilterService.Filter(input, options);

        // The include match wins for the whitelisted sensor; the other cpu sensor is
        // dropped by the include whitelist (it matches no include pattern).
        Assert.Equal(new[] { "cpu-0.package_power0" }, result.Sensors.Select(s => s.Key));
    }

    [Theory]
    [InlineData("cpu-*", "cpu-0.tmp0", true)]
    [InlineData("cpu-*", "gpu-0.tmp0", false)]
    [InlineData("cpu-?", "cpu-0", true)]
    [InlineData("cpu-?", "cpu-00", false)] // '?' matches EXACTLY one character
    [InlineData("*power*", "cpu-0.package_power0", true)]
    [InlineData("*.tmp0", "cpu-0.tmp0", true)]
    [InlineData("CPU-*", "cpu-0.tmp0", false)] // case-sensitive (keys are lowercase by convention)
    [InlineData("*", "anything", true)]
    public void Exclude_GlobDialect(string pattern, string key, bool excluded)
    {
        var sensor = Sensor(key, ComponentGroup.Cpu, SensorType.Temperature, 1.0, "Sensor");
        var options = UnrestrictedTypes(f => f.Exclude.Add(pattern));

        var result = FilterService.Filter([sensor], options);

        Assert.Equal(excluded ? 0 : 1, result.Sensors.Count);
    }

    [Fact]
    public void Patterns_AreTrimmedBeforeMatching()
    {
        var options = WithFilters(f => f.Exclude.Add("  gpu-*  "));

        var result = FilterService.Filter([CpuPower, GpuPower], options);

        Assert.Equal(new[] { "cpu-0.package_power0" }, result.Sensors.Select(s => s.Key));
    }

    [Fact]
    public void Patterns_MatchTheKey_NotTheDisplayName()
    {
        // The misleading display name must not make the sensor match a gpu pattern.
        var mislabeled = Sensor("cpu-0.tmp0", ComponentGroup.Cpu, SensorType.Temperature, 1.0, "GPU Temp");
        var options = UnrestrictedTypes(f => f.Exclude.Add("gpu-*"));

        var result = FilterService.Filter([mislabeled], options);

        Assert.Same(mislabeled, Assert.Single(result.Sensors));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void EmptyPattern_WarnsAndIsIgnored(string pattern)
    {
        // Malformed config entry: Warning + ignore, never fatal — the other patterns
        // keep working.
        var options = WithFilters(f =>
        {
            f.Exclude.Add(pattern);
            f.Exclude.Add("gpu-*");
        });

        var result = FilterService.Filter([CpuPower, GpuPower], options);

        Assert.Equal(new[] { "cpu-0.package_power0" }, result.Sensors.Select(s => s.Key));
        var diagnostic = Assert.Single(result.Diagnostics, d => d.Level == FilterDiagnosticLevel.Warning);
        Assert.Contains("empty or whitespace-only pattern", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal("filter:glob-invalid:exclude:" + pattern, diagnostic.ConditionKey);
    }

    // ---------------------------------------------------------------------
    // Stage 4 — per-sensor overrides
    // ---------------------------------------------------------------------

    [Fact]
    public void EnabledFalse_DropsTheSensor()
    {
        var options = WithFilters(f => f.Overrides["gpu-0.core_power"] = Override(enabled: false));

        var result = FilterService.Filter([CpuPower, GpuPower], options);

        Assert.Equal(new[] { "cpu-0.package_power0" }, result.Sensors.Select(s => s.Key));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void EnabledTrue_BeatsTheExcludeResult()
    {
        // An explicit force-on overrides the stage-3 verdict (but never a toggle drop).
        var options = WithFilters(f =>
        {
            f.Exclude.Add("gpu-*");
            f.Overrides["gpu-0.core_power"] = Override(enabled: true);
        });

        var result = FilterService.Filter([CpuPower, GpuPower], options);

        Assert.Equal(2, result.Sensors.Count);
    }

    [Fact]
    public void EnabledTrue_ResurrectsFromTheIncludeWhitelist()
    {
        // Review N4a: the provisional verdict covers the WHITELIST drop too — a sensor
        // matching no include pattern is re-admitted by `enabled: true` (the exclude
        // case is EnabledTrue_BeatsTheExcludeResult, the type case is
        // Types_EnabledTrueResurrectsATypeExcludedSensor).
        var options = UnrestrictedTypes(f =>
        {
            f.Include.Add("cpu-0.tmp0"); // whitelist: only the cpu temp sensor
            f.Overrides["cpu-0.package_power0"] = Override(enabled: true); // re-admit the power sensor
        });

        var result = FilterService.Filter([CpuPower, CpuTemp], options);

        Assert.Equal(2, result.Sensors.Count);
    }

    [Fact]
    public void NameOverride_IsTrimmedAndApplied()
    {
        var options = WithFilters(f => f.Overrides["cpu-0.package_power0"] = Override(name: "  CPU Package Power (RAPL)  "));

        var result = FilterService.Filter([CpuPower], options);

        var sensor = Assert.Single(result.Sensors);
        Assert.Equal("CPU Package Power (RAPL)", sensor.Name);
        Assert.Equal("cpu-0.package_power0", sensor.Key); // the key is untouched
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void BlankName_WarnsAndKeepsTheRawName()
    {
        // R1 layer 1: a blank resolved name can NEVER reach the discovery publisher —
        // the pipeline falls back to the collector's name with a warning.
        var options = WithFilters(f => f.Overrides["cpu-0.package_power0"] = Override(name: "   "));

        var result = FilterService.Filter([CpuPower], options);

        var sensor = Assert.Single(result.Sensors);
        Assert.Equal("CPU Package Power", sensor.Name); // the raw name survives
        var diagnostic = Assert.Single(result.Diagnostics, d => d.Level == FilterDiagnosticLevel.Warning);
        Assert.Equal("filter:override-name-blank:cpu-0.package_power0", diagnostic.ConditionKey);
        Assert.Contains("blank", diagnostic.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CPU\nPower")]
    [InlineData("CPU\tPower")]
    [InlineData("CPU\u0001Power")]
    [InlineData("CPU\u007fPower")]
    public void ControlCharacterInName_WarnsAndKeepsTheRawName(string name)
    {
        // Review N5 posture: display names are free-form PRINTABLE text but control
        // characters are rejected — they would break the aligned stdout table, could
        // forge log lines and degrade Home Assistant's entity display. Warn + fall
        // back to the raw name (mirrors the topic_key control-char ban).
        var options = WithFilters(f => f.Overrides["cpu-0.package_power0"] = Override(name: name));

        var result = FilterService.Filter([CpuPower], options);

        Assert.Equal("CPU Package Power", Assert.Single(result.Sensors).Name);
        var diagnostic = Assert.Single(result.Diagnostics, d => d.Level == FilterDiagnosticLevel.Warning);
        Assert.Equal("filter:override-name-invalid:cpu-0.package_power0", diagnostic.ConditionKey);
        Assert.Contains("control characters", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NameOverride_AcceptsNonAsciiDisplayText()
    {
        // The control-char ban does NOT restrict legitimate display text: non-ASCII
        // characters (and emoji) pass through untouched.
        var options = WithFilters(f => f.Overrides["cpu-0.package_power0"] = Override(name: "CPU 温度 🌡"));

        var result = FilterService.Filter([CpuPower], options);

        Assert.Equal("CPU 温度 🌡", Assert.Single(result.Sensors).Name);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void TopicKeyOverride_ReplacesTheKeyInOutput()
    {
        var options = WithFilters(f => f.Overrides["cpu-0.package_power0"] = Override(topicKey: "cpu_power"));

        var result = FilterService.Filter([CpuPower], options);

        var sensor = Assert.Single(result.Sensors);
        Assert.Equal("cpu_power", sensor.Key);
        Assert.Equal("CPU Package Power", sensor.Name); // other fields untouched
        Assert.Equal(ComponentGroup.Cpu, sensor.Component);
        Assert.Equal(SensorType.Power, sensor.Type);
        Assert.Equal(62.5, sensor.Value);
    }

    [Theory]
    [InlineData("a/b")]     // level separator
    [InlineData("a+b")]     // single-level wildcard
    [InlineData("a#b")]     // multi-level wildcard
    [InlineData("a\tb")]    // control character
    [InlineData("")]        // blank
    [InlineData("   ")]     // whitespace-only
    public void InvalidTopicKey_WarnsAndKeepsTheRawKey(string topicKey)
    {
        // R1 layer 1: an invalid (incl. blank) topic_key falls back to the raw key with
        // a warning — the publisher never sees a blank topic level.
        var options = WithFilters(f => f.Overrides["cpu-0.package_power0"] = Override(topicKey: topicKey));

        var result = FilterService.Filter([CpuPower], options);

        var sensor = Assert.Single(result.Sensors);
        Assert.Equal("cpu-0.package_power0", sensor.Key);
        var diagnostic = Assert.Single(result.Diagnostics, d => d.Level == FilterDiagnosticLevel.Warning);
        Assert.Equal("filter:override-topic-key-invalid:cpu-0.package_power0", diagnostic.ConditionKey);
    }

    [Fact]
    public void TopicKeyOverride_DotsAndHyphensAreValidSingleLevels()
    {
        // MQTT topic levels accept any UTF-8 except the separators/wildcards; the
        // discovery layer sanitizes its own topic levels, unique ids accept anything.
        var options = WithFilters(f => f.Overrides["cpu-0.package_power0"] = Override(topicKey: "cpu-0.custom_key.v2"));

        var result = FilterService.Filter([CpuPower], options);

        Assert.Equal("cpu-0.custom_key.v2", Assert.Single(result.Sensors).Key);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void Multiplier_CalibratesTheValue()
    {
        var options = WithFilters(f => f.Overrides["cpu-0.package_power0"] = Override(multiplier: 1.5));

        var result = FilterService.Filter([CpuPower], options);

        Assert.Equal(62.5 * 1.5, Assert.Single(result.Sensors).Value, precision: 10);
    }

    [Fact]
    public void MultiplierOverflow_WarnsAndLeavesTheValueUncalibrated()
    {
        // Review N6: the PRODUCT must stay finite (1e308 × 10 overflows) — a
        // non-finite reading must never reach the state payload (the serializer
        // rejects non-finite numbers) or the Phase 5 estimation. Warn + leave the
        // value uncalibrated (the invalid-multiplier posture).
        var huge = Sensor("cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 1.0e308, "CPU Package Power");
        var options = WithFilters(f => f.Overrides["cpu-0.package_power0"] = Override(multiplier: 10.0));

        var result = FilterService.Filter([huge], options);

        Assert.Equal(1.0e308, Assert.Single(result.Sensors).Value);
        var diagnostic = Assert.Single(result.Diagnostics, d => d.Level == FilterDiagnosticLevel.Warning);
        Assert.Equal("filter:override-multiplier-invalid:cpu-0.package_power0", diagnostic.ConditionKey);
        Assert.Contains("non-finite", diagnostic.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-2.5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidMultiplier_WarnsAndLeavesTheValueUncalibrated(double multiplier)
    {
        // The config loader rejects <= 0 / NaN as fatal, but Infinity passes it (the
        // PositiveNumber attribute only checks > 0) and direct construction bypasses
        // the loader — the runtime guard covers all of it: warn + no transform.
        var options = WithFilters(f => f.Overrides["cpu-0.package_power0"] = Override(multiplier: multiplier));

        var result = FilterService.Filter([CpuPower], options);

        Assert.Equal(62.5, Assert.Single(result.Sensors).Value);
        var diagnostic = Assert.Single(result.Diagnostics, d => d.Level == FilterDiagnosticLevel.Warning);
        Assert.Equal("filter:override-multiplier-invalid:cpu-0.package_power0", diagnostic.ConditionKey);
    }

    [Theory]
    [InlineData("cpu-9.tmp0")]       // valid shape, this machine does not report it
    [InlineData("gpu-1.core_temp")]
    public void UnknownOverrideKey_ValidShape_Warns(string key)
    {
        var options = WithFilters(f => f.Overrides[key] = Override(enabled: false));

        var result = FilterService.Filter([CpuPower], options);

        Assert.Single(result.Sensors); // the override changed nothing
        var diagnostic = Assert.Single(result.Diagnostics, d => d.Level == FilterDiagnosticLevel.Warning);
        Assert.Equal("filter:override-key-unmatched:" + key, diagnostic.ConditionKey);
        Assert.Contains("matched no sensor", diagnostic.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not-a-key")]        // no role separator at all
    [InlineData(".tmp0")]            // leading separator
    [InlineData("cpu-0.")]           // empty role
    [InlineData("cpu-0.UPPER")]      // role slugs are lowercase [a-z0-9_]
    [InlineData("cpu-0.tmp0.extra")] // role may not contain further separators
    [InlineData("CPU-0.tmp0")]       // component keys are lowercase (case-sensitive)
    [InlineData("unknown-0.tmp0")]   // unknown component group
    [InlineData("cpu-01.tmp0")]      // leading-zero index — not the canonical form
    [InlineData("cpu-x.tmp0")]       // non-numeric index
    [InlineData("cpu--0.tmp0")]      // empty index
    public void UnknownOverrideKey_InvalidShape_Warns(string key)
    {
        var options = WithFilters(f => f.Overrides[key] = Override(enabled: false));

        var result = FilterService.Filter([CpuPower], options);

        Assert.Single(result.Sensors);
        var diagnostic = Assert.Single(result.Diagnostics, d => d.Level == FilterDiagnosticLevel.Warning);
        Assert.Equal("filter:override-key-invalid:" + key, diagnostic.ConditionKey);
        Assert.Contains("not a valid sensor key", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OverrideKeyMatchingADroppedSensor_IsNotUnknown()
    {
        // The unknown-key check runs against the RAW set: a key matching a sensor the
        // pipeline deliberately drops (toggle/pattern/type) is configured behavior, not
        // a typo — no warning.
        var options = WithToggles(("gpu", false));
        options.SensorFilters.Overrides["gpu-0.core_power"] = Override(topicKey: "gpu_power");

        var result = FilterService.Filter([CpuPower, GpuPower], options);

        Assert.Single(result.Sensors);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void OverridesOnPatternExcludedSensors_AreSilentlyIneffective()
    {
        // Stage-order consequence (review N4c): a sensor dropped by the pattern stage
        // (or the type stage) never reaches override resolution — its name/topic_key/
        // multiplier overrides are silently ineffective (no diagnostics: the sensor is
        // excluded by design; the overrides would apply if it were re-admitted).
        var options = UnrestrictedTypes(f =>
        {
            f.Exclude.Add("gpu-*");
            f.Overrides["gpu-0.core_temp"] = Override(name: "   ", topicKey: "bad/key", multiplier: -1.0);
        });

        var result = FilterService.Filter([CpuPower, GpuTemp], options);

        Assert.Equal(new[] { "cpu-0.package_power0" }, result.Sensors.Select(s => s.Key));
        Assert.Empty(result.Diagnostics); // silent — the excluded sensor's overrides never resolve
    }

    [Fact]
    public void OverridesOnTypeExcludedSensors_AreSilentlyIneffective()
    {
        // The same stage-order consequence for the type stage (default [power]): a
        // temperature sensor dropped by the allow-list never reaches override
        // resolution — its (invalid) overrides are silently ineffective.
        var options = WithFilters(f => f.Overrides["cpu-0.tmp0"] = Override(name: "   ", topicKey: "bad/key"));

        var result = FilterService.Filter([CpuPower, CpuTemp], options);

        Assert.Equal(new[] { "cpu-0.package_power0" }, result.Sensors.Select(s => s.Key));
        Assert.Empty(result.Diagnostics);
    }

    // ---------------------------------------------------------------------
    // Stage 5 — default dedup rules (rule D1: CPU power)
    // ---------------------------------------------------------------------

    [Fact]
    public void Dedup_SuppressesMotherboardCpuPower_WhenCpuPowerIsPresent()
    {
        // The ticket's example: RAPL package power preferred over a motherboard channel
        // measuring the same silicon (name-marked "CPU Power" / "Vcore"); an unrelated
        // motherboard rail ("MB Power") is a different quantity and stays.
        var input = new List<HardwareSensor>
        {
            CpuPower,
            Sensor("motherboard-0.power1", ComponentGroup.Motherboard, SensorType.Power, 40.0, "CPU Power"),
            Sensor("motherboard-0.power2", ComponentGroup.Motherboard, SensorType.Power, 35.0, "Vcore"),
            Sensor("motherboard-0.power3", ComponentGroup.Motherboard, SensorType.Power, 12.0, "MB Power"),
        };

        var result = FilterService.Filter(input, new CollectorOptions());

        Assert.Equal(
            new[] { "cpu-0.package_power0", "motherboard-0.power3" },
            result.Sensors.Select(s => s.Key));

        // Suppressions are Debug diagnostics (expected behavior), one per suppressed sensor.
        Assert.Equal(2, result.Diagnostics.Count(d => d.Level == FilterDiagnosticLevel.Debug));
        var suppression = Assert.Single(result.Diagnostics, d => d.ConditionKey == "filter:dedup-suppressed:motherboard-0.power1");
        Assert.Contains("cpu-0.package_power0", suppression.Message, StringComparison.Ordinal); // names the preferred source
        Assert.Contains("enabled: true", suppression.Message, StringComparison.Ordinal);        // names the escape hatch
    }

    [Fact]
    public void Dedup_KeepsMotherboardPower_WhenNoCpuPowerSourceExists()
    {
        // Without a CPU power sensor there is nothing to double-count — the name
        // heuristic must not fire on its own.
        var input = new List<HardwareSensor>
        {
            Sensor("motherboard-0.power1", ComponentGroup.Motherboard, SensorType.Power, 40.0, "CPU Power"),
        };

        var result = FilterService.Filter(input, new CollectorOptions());

        Assert.Single(result.Sensors);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void Dedup_ExplicitlyEnabledSensor_IsExempt()
    {
        // An `enabled: true` override is explicit user intent — it beats the default
        // rule (a genuinely separate rail labeled "CPU ..." stays). NOTE (review N3):
        // a NAME override would NOT re-admit it — rule D1 keys off the raw name.
        var input = new List<HardwareSensor>
        {
            CpuPower,
            Sensor("motherboard-0.power1", ComponentGroup.Motherboard, SensorType.Power, 40.0, "CPU Power"),
        };
        var options = WithFilters(f => f.Overrides["motherboard-0.power1"] = Override(enabled: true));

        var result = FilterService.Filter(input, options);

        Assert.Equal(2, result.Sensors.Count);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void Dedup_CpuGroupPowerPair_KeptTheyAreDifferentQuantities()
    {
        // Package vs core power (both cpu group) are reported side by side by design —
        // not duplicates (RAPL/LHM/fake all emit the pair).
        var input = new List<HardwareSensor>
        {
            CpuPower,
            Sensor("cpu-0.core_power0", ComponentGroup.Cpu, SensorType.Power, 20.0, "CPU Core Power"),
        };

        var result = FilterService.Filter(input, new CollectorOptions());

        Assert.Equal(2, result.Sensors.Count);
        Assert.Empty(result.Diagnostics);
    }

    [Theory]
    [InlineData(SensorType.Fan, "CPU Fan")]
    [InlineData(SensorType.Voltage, "CPU Vcore")]
    [InlineData(SensorType.Temperature, "CPU Package")]
    public void Dedup_OnlyPowerSensorsQualify(SensorType type, string name)
    {
        // The name heuristic applies to POWER channels only — a fan/voltage/temperature
        // named "CPU ..." is a different physical quantity.
        var input = new List<HardwareSensor>
        {
            CpuPower,
            Sensor("motherboard-0.other", ComponentGroup.Motherboard, type, 1.0, name),
        };
        var options = UnrestrictedTypes(); // the non-power sensors must reach the dedup stage

        var result = FilterService.Filter(input, options);

        Assert.Equal(2, result.Sensors.Count);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void Dedup_NameMatchingIsCaseInsensitive()
    {
        var input = new List<HardwareSensor>
        {
            CpuPower,
            Sensor("motherboard-0.power1", ComponentGroup.Motherboard, SensorType.Power, 40.0, "cpu CORE power"),
        };

        var result = FilterService.Filter(input, new CollectorOptions());

        Assert.Single(result.Sensors);
        Assert.Equal("cpu-0.package_power0", result.Sensors[0].Key);
    }

    [Fact]
    public void Dedup_DoesNotSuppressOtherGroups_EvenWithCpuNames()
    {
        // Review N4b: rule D1 is motherboard-only — a GPU-group sensor named "CPU ..."
        // is a different component's channel, never a CPU-power duplicate.
        var gpuCpuNamed = Sensor("gpu-0.core_power", ComponentGroup.Gpu, SensorType.Power, 45.0, "CPU Core Power");
        var input = new List<HardwareSensor> { CpuPower, gpuCpuNamed };

        var result = FilterService.Filter(input, new CollectorOptions());

        Assert.Equal(2, result.Sensors.Count);
        Assert.Empty(result.Diagnostics);
    }

    // ---------------------------------------------------------------------
    // Resolved topic-key collisions
    // ---------------------------------------------------------------------

    [Fact]
    public void TopicKeyCollision_DropsTheWholeGroup()
    {
        // Two sensors resolving to the same MQTT topic key would produce duplicate
        // state topics / HA entities — the whole group is dropped with a warning.
        var input = new List<HardwareSensor> { CpuTemp, GpuTemp };
        var options = UnrestrictedTypes(f =>
        {
            f.Overrides["cpu-0.tmp0"] = Override(topicKey: "shared_key");
            f.Overrides["gpu-0.core_temp"] = Override(topicKey: "shared_key");
        });

        var result = FilterService.Filter(input, options);

        Assert.Empty(result.Sensors);
        var diagnostic = Assert.Single(result.Diagnostics, d => d.Level == FilterDiagnosticLevel.Warning);
        Assert.Equal("filter:topic-key-collision:shared_key", diagnostic.ConditionKey);
        Assert.Contains("cpu-0.tmp0", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("gpu-0.core_temp", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TopicKeyCollision_WithARawKey_DropsBoth()
    {
        // A rename colliding with another sensor's RAW key is the same hazard.
        var input = new List<HardwareSensor> { CpuTemp, GpuTemp };
        var options = UnrestrictedTypes(f => f.Overrides["cpu-0.tmp0"] = Override(topicKey: "gpu-0.core_temp"));

        var result = FilterService.Filter(input, options);

        Assert.Empty(result.Sensors);
        Assert.Single(result.Diagnostics, d => d.ConditionKey == "filter:topic-key-collision:gpu-0.core_temp");
    }

    [Fact]
    public void DuplicateRawKeys_WithoutOverrides_AreNotAFilterCollision()
    {
        // Two collectors claiming the SAME raw key (a registration bug) is the
        // duplicate-key guard's concern (warn + skip at publishing) — the filter lets
        // both through unchanged. Only overrides creating a resolved-key collision are
        // the filter's collision domain.
        var duplicate = Sensor("cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 62.5, "CPU Package Power");
        var input = new List<HardwareSensor> { duplicate, Sensor("cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 62.5, "CPU Package Power") };

        var result = FilterService.Filter(input, new CollectorOptions());

        Assert.Equal(2, result.Sensors.Count);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void TopicKeyOverride_UniqueKey_CoexistsWithRawKeys()
    {
        // The collision check only fires on duplicates — a unique resolved key is fine,
        // even next to a raw key that looks similar.
        var input = new List<HardwareSensor> { CpuTemp, GpuTemp };
        var options = UnrestrictedTypes(f => f.Overrides["cpu-0.tmp0"] = Override(topicKey: "cpu_temperature"));

        var result = FilterService.Filter(input, options);

        Assert.Equal(2, result.Sensors.Count);
        Assert.Equal("cpu_temperature", result.Sensors[0].Key);
        Assert.Empty(result.Diagnostics);
    }
}