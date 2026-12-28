using Cpt.Core.Configuration;

namespace Cpt.Tests.Configuration;

/// <summary>
/// Data-annotation validation of the bound options: interval &gt;= 1,
/// port 1-65535, qos 0-2, non-empty host (ticket #33: client_id is no longer
/// validated non-empty — empty means "derive computer-power-tracker-&lt;device identity&gt;").
/// </summary>
public class ConfigValidationTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private AppConfigLoadResult Load(string yaml)
    {
        var file = Path.Combine(_temp.RootPath, "config.yaml");
        File.WriteAllText(file, yaml);
        return new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = file });
    }

    [Theory]
    [InlineData("collector:\n  interval_seconds: 0\n")]
    [InlineData("collector:\n  interval_seconds: -5\n")]
    public void IntervalBelowOneSecond_Fails(string yaml)
    {
        var exception = Assert.Throws<ConfigFileException>(() => Load(yaml));

        Assert.Equal(ConfigErrorKind.ValidationFailed, exception.Kind);
        Assert.Contains("interval_seconds", exception.Message);
    }

    [Theory]
    [InlineData("mqtt:\n  port: 0\n")]
    [InlineData("mqtt:\n  port: 70000\n")]
    [InlineData("mqtt:\n  port: -1\n")]
    public void PortOutsideOneTo65535_Fails(string yaml)
    {
        var exception = Assert.Throws<ConfigFileException>(() => Load(yaml));

        Assert.Equal(ConfigErrorKind.ValidationFailed, exception.Kind);
        Assert.Contains("port", exception.Message);
    }

    [Theory]
    [InlineData("mqtt:\n  client_id: \"\"\n")]
    [InlineData("mqtt:\n  client_id: \"   \"\n")]
    [InlineData("mqtt:\n  client_id:\n")]
    public void EmptyClientId_IsAccepted_MeansDeriveFromHostname(string yaml)
    {
        // Ticket #33 semantics change: client_id is no longer validated non-empty —
        // empty/whitespace/null means "derive computer-power-tracker-<device identity>"
        // (the derivation itself lives in MqttPublisher and is covered by its options tests).
        var result = Load(yaml);

        Assert.True(string.IsNullOrWhiteSpace(result.Options.Mqtt.ClientId));
    }

    [Fact]
    public void ValidConfig_PassesValidation()
    {
        var result = Load("""
            mqtt:
              host: broker
              port: 8883
              client_id: cpt
            collector:
              interval_seconds: 1
            estimation:
              vrm_efficiency: 0.95
            logging:
              level: warning
            """);

        Assert.Equal(8883, result.Options.Mqtt.Port);
        Assert.Equal(1, result.Options.Collector.IntervalSeconds);
    }

    [Fact]
    public void Validation_AggregatesAllErrors()
    {
        var exception = Assert.Throws<ConfigFileException>(
            () => Load("mqtt:\n  port: 99999\ncollector:\n  interval_seconds: 0\n"));

        Assert.Contains("port", exception.Message);
        Assert.Contains("interval_seconds", exception.Message);
    }

    [Theory]
    [InlineData("mqtt:\n  qos: 3\n")]
    [InlineData("mqtt:\n  qos: -1\n")]
    [InlineData("mqtt:\n  qos: 100\n")]
    public void QosOutsideZeroToTwo_Fails(string yaml)
    {
        var exception = Assert.Throws<ConfigFileException>(() => Load(yaml));

        Assert.Equal(ConfigErrorKind.ValidationFailed, exception.Kind);
        Assert.Contains("qos", exception.Message);
    }

    [Theory]
    [InlineData("mqtt:\n  qos: 0\n")]
    [InlineData("mqtt:\n  qos: 1\n")]
    [InlineData("mqtt:\n  qos: 2\n")]
    public void QosWithinZeroToTwo_Passes(string yaml)
    {
        var result = Load(yaml);

        Assert.InRange(result.Options.Mqtt.Qos, 0, 2);
    }

    [Theory]
    [InlineData("estimation:\n  vrm_efficiency: 0\n")]
    [InlineData("estimation:\n  vrm_efficiency: -0.5\n")]
    [InlineData("estimation:\n  vrm_efficiency: 1.5\n")]
    public void VrmEfficiencyOutsideValidRange_Fails(string yaml)
    {
        // 0 would cause division by zero (NaN telemetry) in the estimation phase.
        var exception = Assert.Throws<ConfigFileException>(() => Load(yaml));

        Assert.Equal(ConfigErrorKind.ValidationFailed, exception.Kind);
        Assert.Contains("vrm_efficiency", exception.Message);
    }

    [Theory]
    [InlineData("estimation:\n  vrm_efficiency: 0.000001\n")]
    [InlineData("estimation:\n  vrm_efficiency: 1.0\n")]
    [InlineData("estimation:\n  vrm_efficiency: 0.5\n")]
    public void VrmEfficiencyWithinValidRange_Passes(string yaml)
    {
        var result = Load(yaml);

        Assert.InRange(result.Options.Estimation.VrmEfficiency, 0.000001, 1.0);
    }

    [Theory]
    [InlineData("logging:\n  level: trace\n")]
    [InlineData("logging:\n  level: info\n")]
    [InlineData("logging:\n  level: \"\"\n")]
    public void LoggingLevelOutsideWhitelist_Fails(string yaml)
    {
        var exception = Assert.Throws<ConfigFileException>(() => Load(yaml));

        Assert.Equal(ConfigErrorKind.ValidationFailed, exception.Kind);
        Assert.Contains("logging.level", exception.Message);
    }

    [Theory]
    [InlineData("logging:\n  level: DEBUG\n", "DEBUG")]
    [InlineData("logging:\n  level: Verbose\n", "Verbose")]
    [InlineData("logging:\n  level: fatal\n", "fatal")]
    public void LoggingLevelIsCaseInsensitive_Passes(string yaml, string expectedLevel)
    {
        var result = Load(yaml);

        Assert.Equal(expectedLevel, result.Options.Logging.Level);
    }

    [Theory]
    [InlineData("mqtt:\n  host: \"\"\n")]
    [InlineData("mqtt:\n  host: \"   \"\n")]
    [InlineData("mqtt:\n  host:\n")]
    public void EmptyHost_Fails(string yaml)
    {
        var exception = Assert.Throws<ConfigFileException>(() => Load(yaml));

        Assert.Equal(ConfigErrorKind.ValidationFailed, exception.Kind);
        Assert.Contains("mqtt.host", exception.Message);
    }

    [Fact]
    public void EmptyHost_Fails_EvenWhenMqttDisabled()
    {
        // Ticket #33 design decision: mqtt.host stays validated non-empty even when
        // publishing is off — an empty host is a typo in every mode; the off switch is
        // mqtt.enabled: false, not a cleared host.
        var exception = Assert.Throws<ConfigFileException>(
            () => Load("mqtt:\n  enabled: false\n  host: \"\"\n"));

        Assert.Equal(ConfigErrorKind.ValidationFailed, exception.Kind);
        Assert.Contains("mqtt.host", exception.Message);
    }

    [Theory]
    [InlineData("collector:\n  sensor_filters:\n    overrides:\n      \"cpu-0.power\":\n        multiplier: 0\n")]
    [InlineData("collector:\n  sensor_filters:\n    overrides:\n      \"cpu-0.power\":\n        multiplier: -1\n")]
    public void NonPositiveMultiplier_Fails(string yaml)
    {
        // A zero/negative calibration factor is always a mistake.
        var exception = Assert.Throws<ConfigFileException>(() => Load(yaml));

        Assert.Equal(ConfigErrorKind.ValidationFailed, exception.Kind);
        Assert.Contains("multiplier", exception.Message);
    }

    [Fact]
    public void PositiveMultiplier_Passes()
    {
        var result = Load("""
            collector:
              sensor_filters:
                overrides:
                  "cpu-0.power":
                    multiplier: 1.25
            """);

        Assert.Equal(1.25, result.Options.Collector.SensorFilters.Overrides["cpu-0.power"].Multiplier);
    }
}
