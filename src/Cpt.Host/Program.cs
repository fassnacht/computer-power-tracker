using Cpt.Core.Configuration;
using Cpt.Host;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// Computer Power Tracker - console host.
//
// Scope of ticket #1: the configuration system only (YAML config from the home folder
// with overrides and validation). Collectors, MQTT publishing and the logging loop are
// separate tickets; nothing consumes the options yet.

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

// TODO(ticket #3+): register collectors, the MQTT publisher and the sampling loop as
// IHostedService instances and switch to `await host.RunAsync();` to keep the process
// alive. For now the config system is the only wired feature, so the host is built
// (proving the DI + Options wiring) and the app exits cleanly.
using var host = builder.Build();

return 0;
