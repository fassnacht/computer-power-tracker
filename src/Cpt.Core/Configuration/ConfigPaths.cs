namespace Cpt.Core.Configuration;

/// <summary>
/// Controls where <see cref="AppConfigLoader"/> looks for the configuration file.
/// The environment variable value is resolved by the caller (the host) so that
/// path resolution stays injectable and unit-testable without touching real
/// environment state or the real home folder.
/// </summary>
public sealed class AppConfigLoaderOptions
{
    /// <summary>
    /// Value of the <c>--config</c> command-line argument (highest precedence).
    /// </summary>
    public string? CliConfigPath { get; init; }

    /// <summary>
    /// Value of the <c>CPT_CONFIG_PATH</c> environment variable (second precedence).
    /// </summary>
    public string? EnvironmentConfigPath { get; init; }

    /// <summary>
    /// Home directory used to build the default config path
    /// (<c>&lt;home&gt;/.config/computer-power-tracker/config.yaml</c>).
    /// Defaults to the current user's home directory (<see cref="Environment.SpecialFolder.UserProfile"/>);
    /// tests pass a temporary directory instead.
    /// </summary>
    public string? HomeDirectory { get; init; }
}

/// <summary>
/// Resolution of the configuration file path. Precedence:
/// <c>--config</c> CLI argument &gt; <c>CPT_CONFIG_PATH</c> environment variable &gt;
/// default path under the user's home folder.
/// </summary>
public static class ConfigPaths
{
    /// <summary>Name of the environment variable that overrides the default config path.</summary>
    public const string EnvironmentVariableName = "CPT_CONFIG_PATH";

    /// <summary>
    /// Default config path on all OSes: <c>&lt;home&gt;/.config/computer-power-tracker/config.yaml</c>
    /// (Windows: <c>%USERPROFILE%\.config\computer-power-tracker\config.yaml</c>).
    /// </summary>
    /// <param name="homeDirectory">
    /// Optional home directory override (for tests); defaults to the current user's home
    /// directory (<see cref="Environment.SpecialFolder.UserProfile"/>: <c>~</c> on Unix,
    /// <c>%USERPROFILE%</c> on Windows).
    /// </param>
    public static string GetDefaultConfigPath(string? homeDirectory = null)
    {
        var home = string.IsNullOrWhiteSpace(homeDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : homeDirectory;

        return Path.Combine(home, ".config", "computer-power-tracker", "config.yaml");
    }

    /// <summary>
    /// Applies the precedence rules: CLI argument &gt; environment variable &gt; default path.
    /// Blank values are treated as "not set".
    /// </summary>
    public static string ResolveConfigPath(AppConfigLoaderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!string.IsNullOrWhiteSpace(options.CliConfigPath))
        {
            return options.CliConfigPath;
        }

        if (!string.IsNullOrWhiteSpace(options.EnvironmentConfigPath))
        {
            return options.EnvironmentConfigPath;
        }

        return GetDefaultConfigPath(options.HomeDirectory);
    }
}
