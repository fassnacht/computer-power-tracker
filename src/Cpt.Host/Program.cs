using Cpt.Collectors;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.HomeAssistant;
using Cpt.Host;
using Cpt.Host.Diagnose;
using Cpt.Mqtt;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;

// Computer Power Tracker - console host.
//
// Ticket #1: the configuration system (YAML config from the home folder with overrides and
// validation). Ticket #2: sensor collector registration (fake-hardware mode) and the
// --list-sensors CLI flag. Ticket #14: the sampling loop (SamplingWorker) writes merged
// sensor readings to stdout via Serilog every collector.interval_seconds. Ticket #4/#33: the
// MQTT publishing layer (AddMqttPublishing) receives each cycle's readings when mqtt.enabled
// is true (default) and mqtt.host is set; disabled configs get a no-op publisher (no broker
// contact). Ticket #5: the Home Assistant discovery layer (AddHomeAssistantDiscovery) keeps
// retained discovery configs for every published sensor and re-publishes them on every
// (re)connect — always-on when publishing is enabled, no separate flag. Ticket #46: the
// --diagnose one-shot capability report (config-free, read-only — see the branch below).
// Ticket #98: the --version one-shot (config-free — see the branch below). Ticket #13:
// service installation — the host builder wires the Windows service lifetime (context-aware,
// see AddWindowsService below); the Linux side is a systemd unit template
// (packaging/systemd/ — instructions: docs/service-installation.md).

var cli = CliParser.Parse(args);

if (cli.HelpRequested)
{
    Console.WriteLine(CliParser.UsageText);
    return 0;
}

// Ticket #98: --version is a config-free one-shot like --help and --diagnose — print the
// host assembly's informational version (AppVersion — the SAME string the HA discovery
// payload reports) and exit 0. It never loads configuration, contacts no broker and starts
// no sampling loop, so it works with a missing or broken config. Precedence: --help (above)
// > --version > --diagnose > --list-sensors (below) — the cheapest one-shot wins, and like
// --help it also wins over a parse error (the CliParser #17 discipline, extended by #98).
if (cli.VersionRequested)
{
    Console.WriteLine(AppVersion.VersionLine);
    return 0;
}

if (!cli.Success)
{
    Console.Error.WriteLine($"computer-power-tracker: {cli.Error}");
    return 1;
}

foreach (var warning in cli.Warnings)
{
    Console.Error.WriteLine($"computer-power-tracker: warning: {warning}");
}

// Ticket #46: --diagnose is a one-shot, read-only capability report ("what CAN this machine
// monitor, and why not?"). It deliberately runs BEFORE the config is loaded: the diagnosis
// must never read or write configuration, contact a broker or start the sampling loop — and
// it has to work precisely when the config is missing or broken (the "the tool did nothing"
// audience of the ticket). Precedence: --help (above) > --version (above) > --diagnose >
// --list-sensors (below).
// Exit code: 0 = at least one readable power source found, 1 = none — the report itself is
// always written to stdout; the code is the script-friendly signal (documented in --help).
if (cli.DiagnoseRequested)
{
    var diagnoseReport = await new DiagnoseRunner().RunAsync();
    Console.WriteLine(DiagnoseFormatter.Format(diagnoseReport));
    return diagnoseReport.HasReadablePowerSource ? 0 : 1;
}

// Resolve the config file (--config > CPT_CONFIG_PATH > default home-folder path),
// write the default template on first run and validate the result. Config errors must
// abort startup with a clear message, so this runs before the host is built.
AppConfigLoadResult config;
try
{
    config = new AppConfigLoader().Load(new AppConfigLoaderOptions
    {
        CliConfigPath = cli.ConfigPath,
        EnvironmentConfigPath = Environment.GetEnvironmentVariable(ConfigPaths.EnvironmentVariableName),
    });
}
catch (ConfigFileException ex)
{
    Console.Error.WriteLine($"computer-power-tracker: {ex.Message}");
    return 1;
}

if (config.DefaultFileCreated)
{
    Console.WriteLine($"computer-power-tracker: created default config file at '{config.ConfigPath}'");
}

foreach (var warning in config.Warnings)
{
    Console.Error.WriteLine($"computer-power-tracker: warning: {warning}");
}

var builder = Host.CreateApplicationBuilder(args);

// Ticket #13: service installation — Windows service lifetime. AddWindowsService()
// (Microsoft.Extensions.Hosting.WindowsServices) is CONTEXT-AWARE: it activates only when
// the process is hosted by the Service Control Manager (a Windows service); every other
// context — console runs on any OS, including CI — is a no-op, so the default
// ConsoleLifetime (Ctrl+C / SIGTERM graceful shutdown) is untouched (pinned by
// WindowsServiceWiringTests). When active it replaces the lifetime with
// WindowsServiceLifetime: an SCM stop/shutdown drives the SAME graceful host stop SIGTERM
// drives — sampling loop stops, the MQTT publisher announces 'offline' and disconnects,
// Serilog flushes (bounded by the host shutdown timeout, HostOptions.ShutdownTimeout).
// Registration order matters: the default ConsoleLifetime is registered while the builder
// is created; this later registration is the one IHostLifetime resolution picks up.
// Full platform instructions: docs/service-installation.md.
builder.Services.AddWindowsService();

builder.Services.AddSingleton(config);
builder.Services.AddOptions<AppOptions>()
    .Configure(options => options.CopyFrom(config.Options));

// Ticket #14: route all Microsoft.Extensions.Logging output through Serilog (single console
// sink on stdout; minimum level from logging.level, already validated above). dispose: true
// makes the host dispose the Serilog logger AFTER all hosted services have stopped, so every
// log event is flushed before the process exits (relevant once buffered sinks arrive, #4).
builder.Services.AddSerilog(LoggingSetup.CreateLogger(config.Options.Logging), dispose: true);

// Ticket #2: pick collectors from the config (fake-hardware mode for now; platform
// collectors land with tickets #3/#11). Collectors register as ISensorCollector.
builder.Services.AddSensorCollectors(config.Options.Collector);

// Ticket #4/#33: MQTT publishing layer. Publishing activates when mqtt.enabled is true
// (default) and mqtt.host is set (see AddMqttPublishing); disabled configs register a
// no-op publisher, so stdout-only/fake-hardware runs never contact a broker. The
// SamplingWorker below enqueues each cycle's readings to the registered ISensorPublisher.
builder.Services.AddMqttPublishing(config.Options.Mqtt);

// Ticket #5: Home Assistant MQTT discovery — retained discovery configs for every
// published sensor, re-published on every (re)connect. Always-on when publishing is
// enabled (mqtt.enabled, default true — no separate flag); disabled configs register
// nothing. Must follow AddMqttPublishing (discovery rides the publisher's connection
// seams) and precede the SamplingWorker registration below: hosted services stop in
// REVERSE registration order, so sampling stops enqueuing before discovery and the
// publisher wind down.
builder.Services.AddHomeAssistantDiscovery(config.Options);

// Ticket #14: the sampling loop runs for normal invocations. --list-sensors is a one-shot
// dump and must not start the worker (the host is still built below so the listing can
// resolve the registered collectors from DI).
// NOTE: registered AFTER AddMqttPublishing above — hosted services stop in REVERSE
// registration order, so sampling stops enqueuing before the publisher drains its queue,
// announces 'offline' and disconnects (the final cycle's states are still published).
if (!cli.ListSensorsRequested)
{
    builder.Services.AddHostedService<SamplingWorker>();
}

using var host = builder.Build();

if (cli.ListSensorsRequested)
{
    var collectors = host.Services.GetServices<ISensorCollector>().ToList();
    if (collectors.Count == 0)
    {
        Console.WriteLine("computer-power-tracker: no hardware collectors registered for this platform yet — enable collector.fake_hardware to demo.");
        return 0;
    }

    // One failing collector must not take down the listing: warn and continue with the
    // others (matters from ticket #3 on, where multiple platform collectors exist).
    var sensors = new List<SensorSample>();
    var failedCollectors = 0;
    foreach (var collector in collectors)
    {
        try
        {
            sensors.AddRange(await collector.ReadAsync(CancellationToken.None));
        }
        catch (Exception ex)
        {
            failedCollectors++;
            Console.Error.WriteLine($"computer-power-tracker: warning: collector '{collector.Name}' failed to read sensors: {ex.Message}");
        }
    }

    if (sensors.Count == 0)
    {
        Console.WriteLine(failedCollectors > 0
            ? $"computer-power-tracker: no sensors could be read ({failedCollectors} collector(s) failed)."
            : "computer-power-tracker: no sensors discovered.");
        return failedCollectors > 0 ? 1 : 0;
    }

    // Collectors own disjoint key spaces (see ISensorCollector docs); duplicates mean two
    // collectors claim the same sensor, which would later produce duplicate MQTT topics
    // and Home Assistant entities. Warn loudly but keep listing. The sampling loop applies
    // the identical guard (SensorSampler.FindDuplicateKeys), and ticket #4 carries it over
    // to the MQTT publishing path (duplicate keys are not published).
    var duplicateKeys = SensorSampler.FindDuplicateKeys(sensors);
    if (duplicateKeys.Count > 0)
    {
        Console.Error.WriteLine($"computer-power-tracker: warning: duplicate sensor keys across collectors: {string.Join(", ", duplicateKeys)}");
    }

    // Stable output order regardless of collector registration order.
    sensors.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
    Console.WriteLine(SensorTableFormatter.Format(sensors));

    // Ticket #85: alias visibility — the mapping is INSPECTABLE here (what maps where,
    // mapped keys absent on this machine, sensors that exist but are not mapped).
    // Display only: no warnings, no log side effects — the single warn-once channel for
    // unresolved keys is #87 (the #79 no-contradictory-advice discipline).
    Console.WriteLine();
    Console.WriteLine(SensorAliasFormatter.Format(config.Options.Aliases, sensors));
    return 0;
}

// Ticket #14: normal run — keep the process alive and let the SamplingWorker log sensor
// readings to stdout (and, when publishing is enabled, publish them via the MQTT
// publisher registered above). Ctrl+C / SIGTERM triggers the generic host's graceful
// shutdown (Serilog flushed on dispose, exit code 0; the MQTT publisher announces
// 'offline' and disconnects cleanly before the host exits).
await host.RunAsync();
return 0;
