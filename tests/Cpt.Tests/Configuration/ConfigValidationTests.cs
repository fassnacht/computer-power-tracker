using Cpt.Core.Configuration;

namespace Cpt.Tests.Configuration;

/// <summary>
/// Data-annotation validation of the bound options: interval &gt;= 1,
/// port 1-65535, non-empty client_id.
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
    public void EmptyClientId_Fails(string yaml)
    {
        var exception = Assert.Throws<ConfigFileException>(() => Load(yaml));

        Assert.Equal(ConfigErrorKind.ValidationFailed, exception.Kind);
        Assert.Contains("client_id", exception.Message);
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
}
