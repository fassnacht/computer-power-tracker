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
          host: broker.example.com
          port: 1884
          user: cpt
          password: secret
          tls: true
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
            memory: { enabled: true }
            storage: { enabled: true }
            fans: { enabled: true }
            voltages: { enabled: true }
            temperatures: { enabled: true }
          sensor_filters:
            exclude:
              - "cpu#*/temp_*"
            include: []
            overrides:
              "cpu#0/package_power0":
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
        Assert.Equal("localhost", options.Mqtt.Host);
        Assert.Equal(1883, options.Mqtt.Port);
        Assert.Equal("", options.Mqtt.User);
        Assert.Equal("", options.Mqtt.Password);
        Assert.False(options.Mqtt.Tls);
        Assert.Equal("computer-power-tracker", options.Mqtt.ClientId);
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
        Assert.Equal("computer-power-tracker", result.Options.Mqtt.ClientId);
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
              sensor_filters:
                exclude: ["x"]
                exlude: typo
            """);

        var result = new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = file });

        Assert.Equal("broker", result.Options.Mqtt.Host);
        Assert.Equal("debug", result.Options.Logging.Level);
        Assert.Equal(["x"], result.Options.Collector.SensorFilters.Exclude);

        Assert.Contains(result.Warnings, warning => warning.Contains("hostt"));
        Assert.Contains(result.Warnings, warning => warning.Contains("levelm"));
        Assert.Contains(result.Warnings, warning => warning.Contains("bogus_section"));
        Assert.Contains(result.Warnings, warning => warning.Contains("exlude"));
    }

    [Fact]
    public void Load_FullSchema_BindsAllValues()
    {
        var file = Path.Combine(_temp.RootPath, "full.yaml");
        File.WriteAllText(file, FullSchemaYaml);

        var result = new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = file });
        var options = result.Options;

        Assert.Equal("broker.example.com", options.Mqtt.Host);
        Assert.Equal(1884, options.Mqtt.Port);
        Assert.Equal("cpt", options.Mqtt.User);
        Assert.Equal("secret", options.Mqtt.Password);
        Assert.True(options.Mqtt.Tls);
        Assert.Equal("cpt-test", options.Mqtt.ClientId);
        Assert.Equal("cpt2", options.Mqtt.TopicPrefix);
        Assert.Equal("ha", options.Mqtt.DiscoveryPrefix);
        Assert.Equal(2, options.Mqtt.Qos);
        Assert.False(options.Mqtt.Retain);

        Assert.Equal(30, options.Collector.IntervalSeconds);
        Assert.True(options.Collector.FakeHardware);
        Assert.False(options.Collector.Components["cpu"].Enabled);
        Assert.True(options.Collector.Components["gpu"].Enabled);
        Assert.Equal(["cpu#*/temp_*"], options.Collector.SensorFilters.Exclude);
        Assert.Empty(options.Collector.SensorFilters.Include);

        var overrideEntry = Assert.Single(options.Collector.SensorFilters.Overrides);
        Assert.Equal("cpu#0/package_power0", overrideEntry.Key);
        Assert.Equal(false, overrideEntry.Value.Enabled);
        Assert.Equal("cpu_power", overrideEntry.Value.TopicKey);
        Assert.Equal("CPU Package Power", overrideEntry.Value.Name);
        Assert.Equal(1.25, overrideEntry.Value.Multiplier);

        Assert.False(options.Estimation.Enabled);
        Assert.Equal(0.85, options.Estimation.VrmEfficiency);
        Assert.Equal(6, options.Estimation.FixedWatts["ram"]);
        Assert.Equal(2, options.Estimation.FixedWatts["storage"]);

        Assert.Equal("debug", options.Logging.Level);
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
        File.WriteAllText(file, "mqtt:\ncollector:\nestimation:\nlogging:\n");

        var result = new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = file });

        Assert.Equal("localhost", result.Options.Mqtt.Host);
        Assert.Equal(10, result.Options.Collector.IntervalSeconds);
        Assert.True(result.Options.Estimation.Enabled);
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
}
