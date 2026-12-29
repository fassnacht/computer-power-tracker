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

    /// <summary>True when <c>--diagnose</c> was requested (one-shot power-source capability report and exit).</summary>
    public bool DiagnoseRequested { get; init; }

    /// <summary>Non-fatal parsing notices (e.g. unrecognized arguments).</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>Fatal parsing error, or null when parsing succeeded.</summary>
    public string? Error { get; init; }

    /// <summary>True when no fatal error occurred.</summary>
    public bool Success => Error is null;
}

/// <summary>
/// Minimal command-line parsing for the host. Ticket #1 added <c>--config</c>
/// (plus <c>-h</c>/<c>--help</c>); ticket #2 added <c>--list-sensors</c>; ticket #46 added
/// <c>--diagnose</c>. Further options land with their own tickets. Ticket #17: <c>--help</c>
/// has the top precedence — it wins over <c>--diagnose</c>, <c>--list-sensors</c> and over
/// any parse error (including a broken <c>--config</c>).
/// </summary>
public static class CliParser
{
    /// <summary>The config file option.</summary>
    public const string ConfigOption = "--config";

    /// <summary>The option that dumps all discovered sensors and exits.</summary>
    public const string ListSensorsOption = "--list-sensors";

    /// <summary>The option that prints the one-shot power-source capability report and exits (ticket #46).</summary>
    public const string DiagnoseOption = "--diagnose";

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
                            type, kind, value, unit, name) as a table and exit. Works with
                            collector.fake_hardware enabled; without any registered hardware
                            collector a hint is printed instead. Below the table, an
                            alias-resolution section shows which sensor feeds which formula
                            part, which mapped keys are absent on this machine and which
                            sensors exist but are not mapped — display only, no warnings.
          --diagnose        One-shot report of the power sources this machine can actually
                            monitor: per source — exists? readable? why not? — plus the sensor
                            keys the collectors would publish (power only, dry run) and a
                            coverage note. Reads no configuration, contacts no broker and
                            starts no sampling loop, so it also works with a missing or
                            broken config. Exit code: 0 when at least one readable power
                            source is found, 1 when none is (the report is always written to
                            stdout — the code is a script-friendly signal, not a failure of
                            the diagnosis).
          -h, --help        Show this help and exit.

        When several one-shot modes are combined, --help wins over --diagnose, which wins
        over --list-sensors.
        """;

    public static CliParseResult Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        string? configPath = null;
        var helpRequested = false;
        var listSensorsRequested = false;
        var diagnoseRequested = false;
        string? error = null;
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
            else if (arg == DiagnoseOption)
            {
                diagnoseRequested = true;
            }
            else if (arg == ConfigOption)
            {
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    // Ticket #17: remember the error and keep parsing instead of returning
                    // early — a -h/--help later in the argument list must still be seen,
                    // because --help wins over any parse error (top precedence). The
                    // "--"-prefixed next argument is NOT consumed: it stays a flag.
                    error ??= $"{ConfigOption} requires a path argument (e.g. {ConfigOption} /path/to/config.yaml)";
                }
                else
                {
                    configPath = args[++i];
                }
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

        if (error is null && configPath is not null && string.IsNullOrWhiteSpace(configPath))
        {
            error = $"{ConfigOption} requires a non-empty path";
        }

        // Ticket #17: --help (-h) has the top documented precedence — it wins over
        // --diagnose, --list-sensors and (since #17) over a --config parse error too.
        // Program.cs prints the usage and exits 0 whenever HelpRequested is set, so a
        // broken --config must never swallow the help flag.
        if (helpRequested)
        {
            return new CliParseResult
            {
                ConfigPath = configPath,
                HelpRequested = true,
                ListSensorsRequested = listSensorsRequested,
                DiagnoseRequested = diagnoseRequested,
                Warnings = warnings,
            };
        }

        return new CliParseResult
        {
            ConfigPath = configPath,
            HelpRequested = helpRequested,
            ListSensorsRequested = listSensorsRequested,
            DiagnoseRequested = diagnoseRequested,
            Warnings = warnings,
            Error = error,
        };
    }
}
