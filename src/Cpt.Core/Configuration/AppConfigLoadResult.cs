namespace Cpt.Core.Configuration;

/// <summary>
/// Outcome of loading the configuration file: validated options plus metadata
/// (resolved path, whether the default file was just created, non-fatal warnings).
/// </summary>
public sealed record AppConfigLoadResult
{
    /// <summary>Validated options; keys missing from the file hold the built-in defaults.</summary>
    public required AppOptions Options { get; init; }

    /// <summary>The config file path that was used (or, on first run, created).</summary>
    public required string ConfigPath { get; init; }

    /// <summary>
    /// True when no config file existed at the default location, the default template
    /// was written there, and the built-in defaults are in effect.
    /// </summary>
    public bool DefaultFileCreated { get; init; }

    /// <summary>
    /// Non-fatal warnings (unknown keys, empty file, unwritable default location).
    /// The host should surface these to the user.
    /// </summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}
