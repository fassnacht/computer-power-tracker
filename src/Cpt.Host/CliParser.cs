namespace Cpt.Host;

/// <summary>Outcome of parsing the command-line arguments.</summary>
public sealed record CliParseResult
{
    /// <summary>Path given via <c>--config</c>, or null when the option was not used.</summary>
    public string? ConfigPath { get; init; }

    /// <summary>True when <c>-h</c>/<c>--help</c> was requested.</summary>
    public bool HelpRequested { get; init; }

    /// <summary>True when <c>--list-sensors</c> was requested (dump sensors and exit).</summary>
    public bool ListSensorsRequested { get; init; }

    /// <summary>Non-fatal parsing notices (e.g. unrecognized arguments).</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>Fatal parsing error, or null when parsing succeeded.</summary>
    public string? Error { get; init; }

    /// <summary>True when no fatal error occurred.</summary>
    public bool Success => Error is null;
}

/// <summary>
/// Minimal command-line parsing for the host. Ticket #1 added <c>--config</c>
/// (plus <c>-h</c>/<c>--help</c>); ticket #2 added <c>--list-sensors</c>. Further options
/// land with their own tickets.
/// </summary>
public static class CliParser
{
    /// <summary>The config file option.</summary>
    public const string ConfigOption = "--config";

    /// <summary>The option that dumps all discovered sensors and exits.</summary>
    public const string ListSensorsOption = "--list-sensors";

    private const string HelpOptionShort = "-h";
    private const string HelpOptionLong = "--help";

    /// <summary>Usage text shown for <c>-h</c>/<c>--help</c>.</summary>
    public const string UsageText = """
        computer-power-tracker - hardware power telemetry collector

        Usage: computer-power-tracker [options]

        Options:
          --config <path>   Load configuration from <path> instead of the default location
                            (~/.config/computer-power-tracker/config.yaml).
                            The CPT_CONFIG_PATH environment variable is used when --config
                            is not given. Precedence: --config > CPT_CONFIG_PATH > default.
          --list-sensors    Print all currently discovered sensors (key, component group,
                            type, value, unit, name) as a table and exit. Works with
                            collector.fake_hardware enabled; without any registered hardware
                            collector a hint is printed instead.
          -h, --help        Show this help and exit.
        """;

    public static CliParseResult Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        string? configPath = null;
        var helpRequested = false;
        var listSensorsRequested = false;
        var warnings = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            if (arg is HelpOptionShort or HelpOptionLong)
            {
                helpRequested = true;
            }
            else if (arg == ListSensorsOption)
            {
                listSensorsRequested = true;
            }
            else if (arg == ConfigOption)
            {
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    return new CliParseResult
                    {
                        Error = $"{ConfigOption} requires a path argument (e.g. {ConfigOption} /path/to/config.yaml)",
                    };
                }

                configPath = args[++i];
            }
            else if (arg.StartsWith(ConfigOption + "=", StringComparison.Ordinal))
            {
                configPath = arg[(ConfigOption.Length + 1)..];
            }
            else if (arg.StartsWith('-'))
            {
                warnings.Add($"unrecognized option '{arg}' (ignored)");
            }
            else
            {
                warnings.Add($"unrecognized argument '{arg}' (ignored)");
            }
        }

        if (configPath is not null && string.IsNullOrWhiteSpace(configPath))
        {
            return new CliParseResult { Error = $"{ConfigOption} requires a non-empty path" };
        }

        return new CliParseResult
        {
            ConfigPath = configPath,
            HelpRequested = helpRequested,
            ListSensorsRequested = listSensorsRequested,
            Warnings = warnings,
        };
    }
}
