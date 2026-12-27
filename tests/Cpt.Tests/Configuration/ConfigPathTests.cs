using Cpt.Core.Configuration;

namespace Cpt.Tests.Configuration;

/// <summary>
/// Config path resolution: default location under the home folder and the
/// CLI &gt; environment variable &gt; default precedence rules.
/// </summary>
public class ConfigPathTests
{
    [Fact]
    public void GetDefaultConfigPath_IsUnderHomeDotConfigFolder()
    {
        var path = ConfigPaths.GetDefaultConfigPath("/home/tester");

        Assert.Equal(
            Path.Combine("/home/tester", ".config", "computer-power-tracker", "config.yaml"),
            path);
    }

    [Fact]
    public void GetDefaultConfigPath_WithoutHome_UsesCurrentUserHome()
    {
        var path = ConfigPaths.GetDefaultConfigPath();

        var expectedSuffix = Path.Combine(".config", "computer-power-tracker", "config.yaml");
        Assert.EndsWith(expectedSuffix, path);
        Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path);
    }

    [Fact]
    public void ResolveConfigPath_CliArgumentBeatsEnvironmentVariableBeatsDefault()
    {
        var options = new AppConfigLoaderOptions
        {
            HomeDirectory = "/home/tester",
            CliConfigPath = "/from/cli.yaml",
            EnvironmentConfigPath = "/from/env.yaml",
        };

        Assert.Equal("/from/cli.yaml", ConfigPaths.ResolveConfigPath(options));
    }

    [Fact]
    public void ResolveConfigPath_EnvironmentVariableBeatsDefault()
    {
        var options = new AppConfigLoaderOptions
        {
            HomeDirectory = "/home/tester",
            EnvironmentConfigPath = "/from/env.yaml",
        };

        Assert.Equal("/from/env.yaml", ConfigPaths.ResolveConfigPath(options));
    }

    [Fact]
    public void ResolveConfigPath_FallsBackToDefaultPath()
    {
        var options = new AppConfigLoaderOptions { HomeDirectory = "/home/tester" };

        Assert.Equal(
            Path.Combine("/home/tester", ".config", "computer-power-tracker", "config.yaml"),
            ConfigPaths.ResolveConfigPath(options));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("   ", "\t")]
    public void ResolveConfigPath_BlankValuesAreTreatedAsNotSet(string? cliPath, string? envPath)
    {
        var options = new AppConfigLoaderOptions
        {
            HomeDirectory = "/home/tester",
            CliConfigPath = cliPath,
            EnvironmentConfigPath = envPath,
        };

        Assert.Equal(
            Path.Combine("/home/tester", ".config", "computer-power-tracker", "config.yaml"),
            ConfigPaths.ResolveConfigPath(options));
    }

    [Fact]
    public void EnvironmentVariableName_IsCptConfigPath()
    {
        Assert.Equal("CPT_CONFIG_PATH", ConfigPaths.EnvironmentVariableName);
    }
}
