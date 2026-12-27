namespace Cpt.Core.Configuration;

/// <summary>
/// Logging settings (YAML section <c>logging</c>).
/// </summary>
public sealed class LoggingOptions
{
    /// <summary>
    /// Log level. One of the Serilog levels (case-insensitive): verbose, debug,
    /// information, warning, error, fatal. Consumed by the logging loop
    /// introduced in a later ticket.
    /// </summary>
    [LogEventLevel(ErrorMessage = "logging.level must be one of: verbose, debug, information, warning, error, fatal.")]
    public string Level { get; set; } = "information";
}
