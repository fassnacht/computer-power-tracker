using Cpt.Collectors;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.Host;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// Computer Power Tracker - console host.
//
// Ticket #1: the configuration system (YAML config from the home folder with overrides and
// validation). Ticket #2: sensor collector registration (fake-hardware mode) and the
// --list-sensors CLI flag. MQTT publishing and the sampling loop are separate tickets;
// nothing consumes the options beyond collector registration yet.

var cli = CliParser.Parse(args);

if (cli.HelpRequested)
{
    Console.WriteLine(CliParser.UsageText);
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

builder.Services.AddSingleton(config);
builder.Services.AddOptions<AppOptions>()
    .Configure(options => options.CopyFrom(config.Options));

// Ticket #2: pick collectors from the config (fake-hardware mode for now; platform
// collectors land with tickets #3/#11). Collectors register as ISensorCollector.
builder.Services.AddSensorCollectors(config.Options.Collector);

using var host = builder.Build();

if (cli.ListSensorsRequested)
{
    var collectors = host.Services.GetServices<ISensorCollector>().ToList();
    if (collectors.Count == 0)
    {
        Console.WriteLine("computer-power-tracker: no hardware collectors registered for this platform yet — enable collector.fake_hardware to demo.");
        return 0;
    }

    var sensors = new List<HardwareSensor>();
    foreach (var collector in collectors)
    {
        sensors.AddRange(await collector.ReadAsync(CancellationToken.None));
    }

    if (sensors.Count == 0)
    {
        Console.WriteLine("computer-power-tracker: no sensors discovered.");
        return 0;
    }

    // Stable output order regardless of collector registration order.
    sensors.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
    Console.WriteLine(SensorTableFormatter.Format(sensors));
    return 0;
}

// TODO(ticket #3+): register the MQTT publisher and the sampling loop as IHostedService
// instances and switch to `await host.RunAsync();` to keep the process alive. For now the
// config system and --list-sensors are the only wired features, so the host is built
// (proving the DI + Options wiring) and the app exits cleanly.
return 0;
