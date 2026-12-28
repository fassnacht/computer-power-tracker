using Cpt.Core.Configuration;
using Serilog;
using Serilog.Events;

namespace Cpt.Host;

/// <summary>
/// Builds the application's Serilog logger from <see cref="LoggingOptions"/> (ticket #14).
/// The host routes all logging through this single console sink (stdout); the minimum level
/// comes from <c>logging.level</c>, which config validation already whitelists
/// (verbose|debug|information|warning|error|fatal) — parsing here is defensive.
/// </summary>
public static class LoggingSetup
{
    /// <summary>
    /// Creates the logger used by the host: console sink on stdout with the default output
    /// template (<c>[timestamp LEVEL] message</c>) and the configured minimum level.
    /// </summary>
    public static ILogger CreateLogger(LoggingOptions loggingOptions)
    {
        ArgumentNullException.ThrowIfNull(loggingOptions);

        return Configure(loggingOptions)
            .WriteTo.Console()
            .CreateLogger();
    }

    /// <summary>
    /// Logger configuration with the minimum level from <paramref name="loggingOptions"/>
    /// applied — sinks are left to the caller so tests can capture events without a console.
    /// </summary>
    public static LoggerConfiguration Configure(LoggingOptions loggingOptions)
    {
        ArgumentNullException.ThrowIfNull(loggingOptions);

        return new LoggerConfiguration()
            .MinimumLevel.Is(ParseLevel(loggingOptions.Level));
    }

    /// <summary>
    /// Maps a config level name (case-insensitive) to a <see cref="LogEventLevel"/>.
    /// Config validation rejects anything else, so the fallback is only reachable through
    /// direct API misuse.
    /// </summary>
    /// <exception cref="ArgumentException">The name is not a known Serilog level.</exception>
    public static LogEventLevel ParseLevel(string level)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(level);

        return level.Trim().ToLowerInvariant() switch
        {
            "verbose" => LogEventLevel.Verbose,
            "debug" => LogEventLevel.Debug,
            "information" => LogEventLevel.Information,
            "warning" => LogEventLevel.Warning,
            "error" => LogEventLevel.Error,
            "fatal" => LogEventLevel.Fatal,
            _ => throw new ArgumentException(
                $"'{level}' is not a known log level (expected one of: verbose, debug, information, warning, error, fatal).",
                nameof(level)),
        };
    }
}
