namespace Cpt.Core.Configuration;

/// <summary>
/// Logging settings (YAML section <c>logging</c>).
/// </summary>
public sealed class LoggingOptions
{
    /// <summary>
    /// Log level (Serilog levels: verbose, debug, information, warning, error, fatal).
    /// Consumed by the logging loop introduced in a later ticket.
    /// </summary>
    public string Level { get; set; } = "information";
}
