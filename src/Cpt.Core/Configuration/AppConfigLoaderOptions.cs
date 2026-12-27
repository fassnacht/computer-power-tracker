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
