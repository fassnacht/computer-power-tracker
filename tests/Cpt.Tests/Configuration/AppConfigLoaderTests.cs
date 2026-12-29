using Cpt.Core.Configuration;

namespace Cpt.Tests.Configuration;

/// <summary>
/// Loader behavior: first-run default file creation, defaults for missing keys,
/// unknown-key warnings, precedence end to end and parse failures.
/// All tests use temporary directories — the real home folder is never touched.
/// </summary>
public class AppConfigLoaderTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private const string FullSchemaYaml = """
        mqtt:
          enabled: false
          host: broker.example.com
          port: 1884
          user: cpt
          password: secret
          tls: true
          ca_certificate: /etc/cpt/private-ca.pem
          client_id: cpt-test
          topic_prefix: cpt2
          discovery_prefix: ha
          qos: 2
          retain: false

        collector:
          interval_seconds: 30
          fake_hardware: true
          components:
            cpu: { enabled: false }
            gpu: { enabled: true }
            motherboard: { enabled: true }
            storage: { enabled: true }
          sensor_filters:
            exclude:
              - "gpu-*.core_power"
            include: []
            overrides:
              "cpu-0.package_power0":
                enabled: false
                topic_key: cpu_power
                name: CPU Package Power
                multiplier: 1.25

        estimation:
          enabled: false
          vrm_efficiency: 0.85
          fixed_watts:
            ram: 6
            storage: 2

        aliases:
          cpu-0.package_power0: cpu_power
          gpu-0.gpu_package_power0: gpu_power

        publish:
          hardware: true
          aliases: false
          calculated: false

        logging:
          level: debug
        """;

    [Fact]
    public void Load_WhenFileMissing_ReturnsBuiltInDefaults_AndWritesDefaultFile()
    {
        var loaderOptions = new AppConfigLoaderOptions { HomeDirectory = _temp.RootPath };

        var result = new AppConfigLoader().Load(loaderOptions);

        Assert.True(result.DefaultFileCreated);
        Assert.Equal(ConfigPaths.GetDefaultConfigPath(_temp.RootPath), result.ConfigPath);
        Assert.True(File.Exists(result.ConfigPath));

        var options = result.Options;
        Assert.True(options.Mqtt.Enabled); // ticket #33: no enabled key → publishing stays on (backward compat)
        Assert.Equal("localhost", options.Mqtt.Host);
        Assert.Equal(1883, options.Mqtt.Port);
        Assert.Equal("", options.Mqtt.User);
        Assert.Equal("", options.Mqtt.Password);
        Assert.False(options.Mqtt.Tls);
        Assert.Equal("", options.Mqtt.CaCertificate);
        Assert.Equal("", options.Mqtt.ClientId); // empty → the publisher derives computer-power-tracker-<hostname>
        Assert.Equal("", options.Mqtt.DeviceName); // empty → machine hostname (backward compatible)
        Assert.Equal("cpt", options.Mqtt.TopicPrefix);
        Assert.Equal("homeassistant", options.Mqtt.DiscoveryPrefix);
        Assert.Equal(1, options.Mqtt.Qos);
        Assert.True(options.Mqtt.Retain);

        Assert.Equal(10, options.Collector.IntervalSeconds);
        Assert.False(options.Collector.FakeHardware);
        Assert.Equal(CollectorOptions.DefaultComponentNames.Count, options.Collector.Components.Count);
        Assert.All(options.Collector.Components.Values, component => Assert.True(component.Enabled));
        Assert.Empty(options.Collector.SensorFilters.Exclude);
        Assert.Empty(options.Collector.SensorFilters.Include);
        Assert.Empty(options.Collector.SensorFilters.Overrides);

        Assert.True(options.Estimation.Enabled);
        Assert.Equal(0.9, options.Estimation.VrmEfficiency);
        Assert.Equal(5, options.Estimation.FixedWatts["ram"]);
        Assert.Equal(3, options.Estimation.FixedWatts["storage"]);
        Assert.Equal(4, options.Estimation.FixedWatts["fans"]);
        Assert.Equal(2, options.Estimation.FixedWatts["usb_peripherals"]);

        // Ticket #88: the publish defaults — the default publish set is {aliased
        // hardware} ∪ {calculated}; the raw unaliased hardware sensors are OFF.
        Assert.False(options.Publish.Hardware);
        Assert.True(options.Publish.Aliases);
        Assert.True(options.Publish.Calculated);

        Assert.Equal("information", options.Logging.Level);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Load_WrittenDefaultFile_IsValidYaml_AndRoundTripsToTheSameDefaults()
    {
        var loaderOptions = new AppConfigLoaderOptions { HomeDirectory = _temp.RootPath };

        var first = new AppConfigLoader().Load(loaderOptions);
        Assert.True(first.DefaultFileCreated);

        var written = File.ReadAllText(first.ConfigPath);
        Assert.StartsWith("#", written);
        Assert.Contains("mqtt:", written);
        Assert.Contains("collector:", written);
        Assert.Contains("estimation:", written);
        Assert.Contains("aliases:", written); // ticket #83: the template carries the section
        Assert.Contains("publish:", written); // ticket #88: the template carries the section
        Assert.Contains("logging:", written);

        var second = new AppConfigLoader().Load(loaderOptions);
        Assert.False(second.DefaultFileCreated);
        Assert.Equal(first.Options.Mqtt.Host, second.Options.Mqtt.Host);
        Assert.Equal(first.Options.Mqtt.Port, second.Options.Mqtt.Port);
        Assert.Equal(first.Options.Mqtt.ClientId, second.Options.Mqtt.ClientId);
        Assert.Equal(first.Options.Collector.IntervalSeconds, second.Options.Collector.IntervalSeconds);
        Assert.Equal(first.Options.Collector.Components.Count, second.Options.Collector.Components.Count);
        Assert.Equal(first.Options.Estimation.VrmEfficiency, second.Options.Estimation.VrmEfficiency);
        Assert.Equal(first.Options.Estimation.FixedWatts.Count, second.Options.Estimation.FixedWatts.Count);
        Assert.Equal(first.Options.Publish.Hardware, second.Options.Publish.Hardware); // ticket #88
        Assert.Equal(first.Options.Publish.Aliases, second.Options.Publish.Aliases);
        Assert.Equal(first.Options.Publish.Calculated, second.Options.Publish.Calculated);
        Assert.Equal(first.Options.Logging.Level, second.Options.Logging.Level);
        Assert.Empty(second.Warnings);
    }

    [Fact]
    public void Load_ExistingFileAtDefaultPath_DoesNotRewriteIt()
    {
        var defaultPath = ConfigPaths.GetDefaultConfigPath(_temp.RootPath);
        Directory.CreateDirectory(Path.GetDirectoryName(defaultPath)!);
        File.WriteAllText(defaultPath, "mqtt:\n  port: 2883\n");

        var result = new AppConfigLoader().Load(new AppConfigLoaderOptions { HomeDirectory = _temp.RootPath });

        Assert.False(result.DefaultFileCreated);
        Assert.Equal(2883, result.Options.Mqtt.Port);
        Assert.Equal("localhost", result.Options.Mqtt.Host); // missing key -> default
    }

    [Fact]
    public void Load_ExplicitlyRequestedMissingFile_ThrowsFileNotFoundNamingTheFile()
    {
        var missing = Path.Combine(_temp.RootPath, "custom", "nope.yaml");

        var exception = Assert.Throws<ConfigFileException>(
            () => new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = missing }));

        Assert.Equal(ConfigErrorKind.FileNotFound, exception.Kind);
        Assert.Equal(missing, exception.FilePath);
        Assert.Contains(missing, exception.Message);
    }

    [Fact]
    public void Load_ExplicitPath_WinsOverEnvironmentVariable()
    {
        var envFile = Path.Combine(_temp.RootPath, "env.yaml");
        var cliFile = Path.Combine(_temp.RootPath, "cli.yaml");
        File.WriteAllText(envFile, "mqtt:\n  port: 1885\n");
        File.WriteAllText(cliFile, "mqtt:\n  port: 1886\n");

        var result = new AppConfigLoader().Load(new AppConfigLoaderOptions
        {
            CliConfigPath = cliFile,
            EnvironmentConfigPath = envFile,
        });

        Assert.Equal(cliFile, result.ConfigPath);
        Assert.Equal(1886, result.Options.Mqtt.Port);
    }

    [Fact]
    public void Load_EnvironmentVariable_WinsOverDefaultPath()
    {
        var envFile = Path.Combine(_temp.RootPath, "env.yaml");
        File.WriteAllText(envFile, "mqtt:\n  port: 1887\n");

        var result = new AppConfigLoader().Load(new AppConfigLoaderOptions
        {
            HomeDirectory = _temp.RootPath,
            EnvironmentConfigPath = envFile,
        });

        Assert.Equal(envFile, result.ConfigPath);
        Assert.Equal(1887, result.Options.Mqtt.Port);
        Assert.False(File.Exists(ConfigPaths.GetDefaultConfigPath(_temp.RootPath)));
    }

    [Fact]
    public void Load_MissingKeys_FallBackToBuiltInDefaults()
    {
        var file = Path.Combine(_temp.RootPath, "partial.yaml");
        File.WriteAllText(file, """
            mqtt:
              port: 1884
            collector:
              interval_seconds: 5
            """);

        var result = new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = file });

        Assert.Equal(1884, result.Options.Mqtt.Port);
        Assert.Equal("localhost", result.Options.Mqtt.Host);
        Assert.True(result.Options.Mqtt.Enabled); // ticket #33: missing enabled key → default true
        Assert.Equal("", result.Options.Mqtt.ClientId); // empty → derived from the hostname (MqttPublisher)
        Assert.Equal(1, result.Options.Mqtt.Qos);
        Assert.True(result.Options.Mqtt.Retain);
        Assert.Equal(5, result.Options.Collector.IntervalSeconds);
        Assert.False(result.Options.Collector.FakeHardware);
        Assert.Equal(CollectorOptions.DefaultComponentNames.Count, result.Options.Collector.Components.Count);
        Assert.All(result.Options.Collector.Components.Values, component => Assert.True(component.Enabled));
        Assert.True(result.Options.Estimation.Enabled);
        Assert.Equal(0.9, result.Options.Estimation.VrmEfficiency);
        Assert.Equal(4, result.Options.Estimation.FixedWatts.Count);
        Assert.Equal("information", result.Options.Logging.Level);
    }

    [Fact]
    public void Load_ConfigWithoutTicket33Keys_KeepsPreviousBehavior()
    {
        // Backward compat (ticket #33): a config written before the new keys exists —
        // without enabled/ca_certificate it must behave exactly as before: publishing
        // enabled (host default non-empty), no CA knob (OS trust store), no warnings.
        var file = Path.Combine(_temp.RootPath, "legacy.yaml");
        File.WriteAllText(file, """
            mqtt:
              host: broker
            """);

        var result = new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = file });

        Assert.True(result.Options.Mqtt.Enabled);
        Assert.Equal("", result.Options.Mqtt.CaCertificate);
        Assert.Equal("", result.Options.Mqtt.DeviceName); // absent key → machine hostname (today's behavior)
        Assert.Empty(result.Warnings); // enabled/ca_certificate/device_name are known keys — no spurious warnings
    }

    [Fact]
    public void Load_Ticket33Keys_AreBound()
    {
        var file = Path.Combine(_temp.RootPath, "ticket33.yaml");
        File.WriteAllText(file, """
            mqtt:
              enabled: false
              ca_certificate: /etc/cpt/private-ca.pem
              device_name: work-laptop
            """);

        var result = new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = file });

        Assert.False(result.Options.Mqtt.Enabled);
        Assert.Equal("/etc/cpt/private-ca.pem", result.Options.Mqtt.CaCertificate);
        Assert.Equal("work-laptop", result.Options.Mqtt.DeviceName);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Load_PartialComponentsAndFixedWatts_AreMergedWithDefaults()
    {
        var file = Path.Combine(_temp.RootPath, "partial.yaml");
        File.WriteAllText(file, """
            collector:
              components:
                gpu: { enabled: false }
            estimation:
              fixed_watts:
                ram: 6
            """);

        var result = new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = file });

        Assert.False(result.Options.Collector.Components["gpu"].Enabled);
        Assert.True(result.Options.Collector.Components["cpu"].Enabled); // merged default
        Assert.Equal(CollectorOptions.DefaultComponentNames.Count, result.Options.Collector.Components.Count);
        Assert.Equal(6, result.Options.Estimation.FixedWatts["ram"]);
        Assert.Equal(3, result.Options.Estimation.FixedWatts["storage"]); // merged default
        Assert.Equal(4, result.Options.Estimation.FixedWatts.Count);
    }

    [Fact]
    public void Load_UnknownKeys_AreIgnoredWithWarnings()
    {
        var file = Path.Combine(_temp.RootPath, "unknown.yaml");
        File.WriteAllText(file, """
            mqtt:
              host: broker
              hostt: typo
            logging:
              level: debug
              levelm: typo
            bogus_section:
              a: 1
            collector:
              components:
                memory:
                  enabled: true
                fans:
                  enabled: true
                voltages:
                  enabled: true
                temperatures:
                  enabled: true
              sensor_filters:
                exclude: ["x"]
                exlude: typo
                types: [power]
            publish:
              hardware: true
              estimated: typo   # ticket #88: deliberately NO estimated toggle exists
            """);

        var result = new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = file });

        Assert.Equal("broker", result.Options.Mqtt.Host);
        Assert.Equal("debug", result.Options.Logging.Level);
        Assert.Equal(["x"], result.Options.Collector.SensorFilters.Exclude);
        Assert.True(result.Options.Publish.Hardware); // the valid sibling key still binds

        Assert.Contains(result.Warnings, warning => warning.Contains("hostt"));
        Assert.Contains(result.Warnings, warning => warning.Contains("levelm"));
        Assert.Contains(result.Warnings, warning => warning.Contains("bogus_section"));
        Assert.Contains(result.Warnings, warning => warning.Contains("exlude"));
        // Ticket #88: `publish.estimated` is not a key — a config reaching for an
        // estimated-publish toggle gets the standard unknown-key warning (the toggle
        // is a deliberate maintainer decision, not an oversight).
        Assert.Contains(result.Warnings, warning => warning.Contains("publish.estimated"));
        // Ticket #45: the pre-cut `types:` key is inert — the established unknown-key
        // warning path drops it (never fatal), like every stale config key.
        Assert.Contains(result.Warnings, warning => warning.Contains("collector.sensor_filters.types"));
        // Ticket #45 (review F1): the removed component groups are inert the same way —
        // an existing config that still names them keeps loading, warned but never fatal.
        Assert.Contains(result.Warnings, warning => warning.Contains("collector.components.memory"));
        Assert.Contains(result.Warnings, warning => warning.Contains("collector.components.fans"));
        Assert.Contains(result.Warnings, warning => warning.Contains("collector.components.voltages"));
        Assert.Contains(result.Warnings, warning => warning.Contains("collector.components.temperatures"));
    }

    [Fact]
    public void Load_FullSchema_BindsAllValues()
    {
        var file = Path.Combine(_temp.RootPath, "full.yaml");
        File.WriteAllText(file, FullSchemaYaml);

        var result = new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = file });
        var options = result.Options;

        Assert.False(options.Mqtt.Enabled);
        Assert.Equal("broker.example.com", options.Mqtt.Host);
        Assert.Equal(1884, options.Mqtt.Port);
        Assert.Equal("cpt", options.Mqtt.User);
        Assert.Equal("secret", options.Mqtt.Password);
        Assert.True(options.Mqtt.Tls);
        // The loader binds the CA path verbatim — the file itself is validated (fail
        // fast) by MqttPublisher when publishing is enabled, not here.
        Assert.Equal("/etc/cpt/private-ca.pem", options.Mqtt.CaCertificate);
        Assert.Equal("cpt-test", options.Mqtt.ClientId);
        Assert.Equal("cpt2", options.Mqtt.TopicPrefix);
        Assert.Equal("ha", options.Mqtt.DiscoveryPrefix);
        Assert.Equal(2, options.Mqtt.Qos);
        Assert.False(options.Mqtt.Retain);

        Assert.Equal(30, options.Collector.IntervalSeconds);
        Assert.True(options.Collector.FakeHardware);
        Assert.False(options.Collector.Components["cpu"].Enabled);
        Assert.True(options.Collector.Components["gpu"].Enabled);
        Assert.Equal(["gpu-*.core_power"], options.Collector.SensorFilters.Exclude);
        Assert.Empty(options.Collector.SensorFilters.Include);

        var overrideEntry = Assert.Single(options.Collector.SensorFilters.Overrides);
        Assert.Equal("cpu-0.package_power0", overrideEntry.Key);
        Assert.Equal(false, overrideEntry.Value.Enabled);
        Assert.Equal("cpu_power", overrideEntry.Value.TopicKey);
        Assert.Equal("CPU Package Power", overrideEntry.Value.Name);
        Assert.Equal(1.25, overrideEntry.Value.Multiplier);

        Assert.False(options.Estimation.Enabled);
        Assert.Equal(0.85, options.Estimation.VrmEfficiency);
        Assert.Equal(6, options.Estimation.FixedWatts["ram"]);
        Assert.Equal(2, options.Estimation.FixedWatts["storage"]);

        // aliases (ticket #83) — the valid 1:1 map binds verbatim.
        Assert.Equal("cpu_power", options.Aliases["cpu-0.package_power0"]);
        Assert.Equal("gpu_power", options.Aliases["gpu-0.gpu_package_power0"]);

        // publish (ticket #88) — all three booleans bind (the values differ from the
        // defaults on purpose, so every binding is proven, not just the defaults').
        Assert.True(options.Publish.Hardware);
        Assert.False(options.Publish.Aliases);
        Assert.False(options.Publish.Calculated);

        Assert.Equal("debug", options.Logging.Level);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Load_PublishSection_PartialKeys_FallBackToTheBuiltInDefaults()
    {
        // Ticket #88: the publish keys are independent — a config that names only one
        // keeps the built-in default for the others (the same per-key fallback posture
        // as every other section).
        var file = Path.Combine(_temp.RootPath, "publish-partial.yaml");
        File.WriteAllText(file, """
            publish:
              hardware: true
            """);

        var result = new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = file });

        Assert.True(result.Options.Publish.Hardware); // the explicit key binds
        Assert.True(result.Options.Publish.Aliases);  // absent → built-in default
        Assert.True(result.Options.Publish.Calculated);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Load_PublishSection_EmptyBody_UsesTheBuiltInDefaults()
    {
        // Ticket #88: `publish:` with an empty body deserializes to null — the loader
        // replaces it with the built-in publish defaults (the Normalize posture, like
        // every other section's null body).
        var file = Path.Combine(_temp.RootPath, "publish-empty.yaml");
        File.WriteAllText(file, "publish:\n");

        var result = new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = file });

        Assert.False(result.Options.Publish.Hardware);
        Assert.True(result.Options.Publish.Aliases);
        Assert.True(result.Options.Publish.Calculated);
        Assert.Empty(result.Warnings);
    }

    [Theory]
    [InlineData("")]
    [InlineData("# only a comment\n")]
    public void Load_EmptyFile_UsesDefaults(string yaml)
    {
        var file = Path.Combine(_temp.RootPath, "empty.yaml");
        File.WriteAllText(file, yaml);

        var result = new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = file });

        Assert.Equal(AppConfigDefaults.Create().Mqtt.Port, result.Options.Mqtt.Port);
        Assert.Equal(AppConfigDefaults.Create().Collector.IntervalSeconds, result.Options.Collector.IntervalSeconds);
        Assert.Equal(AppConfigDefaults.Create().Estimation.VrmEfficiency, result.Options.Estimation.VrmEfficiency);
        Assert.NotEmpty(result.Warnings);
    }

    [Fact]
    public void Load_ExplicitNullSection_FallsBackToDefaults()
    {
        var file = Path.Combine(_temp.RootPath, "nulls.yaml");
        File.WriteAllText(file, "mqtt:\ncollector:\nestimation:\npublish:\nlogging:\n");

        var result = new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = file });

        Assert.Equal("localhost", result.Options.Mqtt.Host);
        Assert.Equal(10, result.Options.Collector.IntervalSeconds);
        Assert.True(result.Options.Estimation.Enabled);
        Assert.False(result.Options.Publish.Hardware); // ticket #88: null body → built-in defaults
        Assert.Equal("information", result.Options.Logging.Level);
    }

    [Theory]
    [InlineData("mqtt: {host: localhost")]          // unterminated flow mapping
    [InlineData("mqtt: localhost\n  port: 1883")]   // bad indentation / scalar where mapping expected
    [InlineData("\t- broken: tab indentation\n")]  // tab used for indentation
    public void Load_BrokenYaml_ThrowsParseErrorNamingFileAndProblem(string yaml)
    {
        var file = Path.Combine(_temp.RootPath, "broken.yaml");
        File.WriteAllText(file, yaml);

        var exception = Assert.Throws<ConfigFileException>(
            () => new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = file }));

        Assert.Equal(ConfigErrorKind.ParseError, exception.Kind);
        Assert.Equal(file, exception.FilePath);
        Assert.Contains(file, exception.Message);
        Assert.Contains("parse", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Load_TypeMismatch_ThrowsParseError()
    {
        var file = Path.Combine(_temp.RootPath, "type.yaml");
        File.WriteAllText(file, "collector:\n  interval_seconds: ten\n");

        var exception = Assert.Throws<ConfigFileException>(
            () => new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = file }));

        Assert.Equal(ConfigErrorKind.ParseError, exception.Kind);
        Assert.Contains(file, exception.Message);
    }

    [Fact]
    public void Load_FirstRun_WritesFileAndDirectoryWithOwnerOnlyPermissions()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Unix file modes do not apply; on Windows the file inherits the
                    // ACLs of the user profile (see AppConfigLoader.WriteDefaultConfigFile).
        }

        var result = new AppConfigLoader().Load(new AppConfigLoaderOptions { HomeDirectory = _temp.RootPath });

        Assert.True(result.DefaultFileCreated);
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite, // 600
            File.GetUnixFileMode(result.ConfigPath));
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, // 700
            new DirectoryInfo(Path.GetDirectoryName(result.ConfigPath)!).UnixFileMode);
    }

    [Fact]
    public void Load_MultiDocumentYaml_ThrowsClearParseError()
    {
        var file = Path.Combine(_temp.RootPath, "multidoc.yaml");
        File.WriteAllText(file, "mqtt:\n  port: 1883\n---\nmqtt:\n  port: 1884\n");

        var exception = Assert.Throws<ConfigFileException>(
            () => new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = file }));

        Assert.Equal(ConfigErrorKind.ParseError, exception.Kind);
        Assert.Contains(file, exception.Message);
        Assert.Contains("multiple YAML documents", exception.Message);
    }

    [Theory]
    [InlineData("collector:\n  interval_seconds: CPTSENTINELINT9X7\n", "CPTSENTINELINT9X7")]
    [InlineData("collector:\n  fake_hardware: CPTSENTINELBOOL4Z\n", "CPTSENTINELBOOL4Z")]
    public void Load_ConversionError_NeverEchoesRawConfigValues(string yaml, string sentinel)
    {
        // Regression (review m2): stderr ends up in journald/CI logs and the config will
        // hold credentials from phase 2 on, so parse/conversion errors must report
        // position and expected type — never the offending scalar.
        var file = Path.Combine(_temp.RootPath, "sentinel.yaml");
        File.WriteAllText(file, yaml);

        var exception = Assert.Throws<ConfigFileException>(
            () => new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = file }));

        Assert.Equal(ConfigErrorKind.ParseError, exception.Kind);
        Assert.DoesNotContain(sentinel, exception.Message);
        Assert.Contains(file, exception.Message);
        Assert.Contains("line", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Load_ComponentGroupKeys_AreCaseNormalized_AndUnknownGroupsWarned()
    {
        // Review m4: "CPU" used to produce a second entry next to the default "cpu"
        // without disabling anything. Known groups must be case-insensitive.
        var file = Path.Combine(_temp.RootPath, "case.yaml");
        File.WriteAllText(file, """
            collector:
              components:
                CPU: { enabled: false }
                GPU: { enabled: false }
                Bogus: { enabled: false }
            """);

        var result = new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = file });

        Assert.Equal(CollectorOptions.DefaultComponentNames.Count, result.Options.Collector.Components.Count);
        Assert.False(result.Options.Collector.Components["cpu"].Enabled);
        Assert.False(result.Options.Collector.Components["gpu"].Enabled);
        Assert.True(result.Options.Collector.Components["motherboard"].Enabled); // merged default
        Assert.DoesNotContain(result.Warnings, warning => warning.Contains("CPU"));
        Assert.DoesNotContain(result.Warnings, warning => warning.Contains("GPU"));
        Assert.Contains(result.Warnings, warning => warning.Contains("Bogus"));
    }

    [Fact]
    public void Load_FixedWattsKeys_AreCaseNormalized_AndUnknownKeysWarned()
    {
        var file = Path.Combine(_temp.RootPath, "case.yaml");
        File.WriteAllText(file, """
            estimation:
              fixed_watts:
                RAM: 6
                BOGUS: 3
            """);

        var result = new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = file });

        Assert.Equal(4, result.Options.Estimation.FixedWatts.Count);
        Assert.Equal(6, result.Options.Estimation.FixedWatts["ram"]);
        Assert.Equal(3, result.Options.Estimation.FixedWatts["storage"]); // merged default
        Assert.DoesNotContain(result.Warnings, warning => warning.Contains("RAM"));
        Assert.Contains(result.Warnings, warning => warning.Contains("BOGUS"));
    }

    [Fact]
    public void Load_DefaultLocationUnwritable_WarnsAndContinuesWithDefaults()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // chmod-based simulation is Unix-only.
        }

        var configDirectory = Path.Combine(_temp.RootPath, ".config", "computer-power-tracker");
        Directory.CreateDirectory(configDirectory);
        new DirectoryInfo(configDirectory).UnixFileMode =
            UnixFileMode.UserRead | UnixFileMode.UserExecute; // 500: owner cannot write

        try
        {
            var result = new AppConfigLoader().Load(new AppConfigLoaderOptions { HomeDirectory = _temp.RootPath });

            // Degradation path: never fatal — warn and continue with the built-in defaults.
            Assert.False(result.DefaultFileCreated);
            Assert.False(File.Exists(ConfigPaths.GetDefaultConfigPath(_temp.RootPath)));
            Assert.Equal(AppConfigDefaults.Create().Mqtt.Port, result.Options.Mqtt.Port);
            Assert.Contains(result.Warnings, warning => warning.Contains("could not write default config file"));
        }
        finally
        {
            new DirectoryInfo(configDirectory).UnixFileMode =
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute; // allow cleanup
        }
    }

    [Fact]
    public void Load_DefaultPathIsADirectory_WarnsAndContinuesWithDefaults()
    {
        var configPath = ConfigPaths.GetDefaultConfigPath(_temp.RootPath);
        Directory.CreateDirectory(configPath); // a directory sits where the config file should be

        var result = new AppConfigLoader().Load(new AppConfigLoaderOptions { HomeDirectory = _temp.RootPath });

        Assert.False(result.DefaultFileCreated);
        Assert.True(Directory.Exists(configPath));
        Assert.Equal(AppConfigDefaults.Create().Mqtt.Port, result.Options.Mqtt.Port);
        Assert.Contains(result.Warnings, warning => warning.Contains("could not write default config file"));
    }

    [Fact]
    public void Load_ExplicitFileUnreadable_ThrowsUnreadable()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // chmod-based simulation is Unix-only.
        }

        var file = Path.Combine(_temp.RootPath, "locked.yaml");
        File.WriteAllText(file, "mqtt:\n  port: 1883\n");
        File.SetUnixFileMode(file, UnixFileMode.None); // 000: even the owner cannot read

        try
        {
            var exception = Assert.Throws<ConfigFileException>(
                () => new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = file }));

            Assert.Equal(ConfigErrorKind.Unreadable, exception.Kind);
            Assert.Equal(file, exception.FilePath);
            Assert.Contains(file, exception.Message);
        }
        finally
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite); // allow cleanup
        }
    }

    [Fact]
    public void Load_PathWithNullCharacter_ThrowsInvalidPath()
    {
        var exception = Assert.Throws<ConfigFileException>(
            () => new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = "/tmp/cpt\0invalid.yaml" }));

        Assert.Equal(ConfigErrorKind.InvalidPath, exception.Kind);
    }
}
