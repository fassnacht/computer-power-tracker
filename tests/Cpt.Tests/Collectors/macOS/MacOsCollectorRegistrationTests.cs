using Cpt.Collectors;
using Cpt.Collectors.Linux;
using Cpt.Collectors.macOS;
using Cpt.Core.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Cpt.Tests.Collectors.macOS;

/// <summary>
/// macOS-only registration of the ticket #12 collector via the internal platform seam
/// (<c>AddSensorCollectors(options, linux: …, windows: …, macOs: …)</c>): the flags replace
/// <see cref="OperatingSystem.IsMacOS"/> so the macOS path is verifiable on any OS (CI
/// runs ubuntu + Windows — the macOS registration would never execute there otherwise).
/// Resolving the registration on a non-macOS machine is safe by design: the
/// production <see cref="RootAccessProbe"/> constructor is libc-free (the geteuid call
/// sits behind its OS gate — the WmiSystemInfo pattern, ticket #36), the
/// <see cref="ProcessRunner"/> is plain <see cref="System.Diagnostics.Process"/>, and the
/// collector constructor only stores references. The public overload's real-platform
/// behavior is covered by <see cref="Collectors.CollectorRegistrationTests"/>.
/// </summary>
public class MacOsCollectorRegistrationTests
{
    [Fact]
    public void AddSensorCollectors_NoPlatformFlags_FakeOff_RegistersNothing()
    {
        var services = new ServiceCollection();

        services.AddSensorCollectors(new CollectorOptions { FakeHardware = false }, linux: false, windows: false, macOs: false);

        Assert.Empty(services.BuildServiceProvider().GetServices<ISensorCollector>());
    }

    [Fact]
    public void AddSensorCollectors_MacOs_FakeOff_RegistersPowerMetricsCollector()
    {
        var services = new ServiceCollection();
        services.AddLogging(); // the collector resolves ILogger<T> through DI

        services.AddSensorCollectors(new CollectorOptions { FakeHardware = false }, linux: false, windows: false, macOs: true);

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        var collector = Assert.Single(collectors);
        Assert.IsType<PowerMetricsCollector>(collector);
        Assert.Equal(PowerMetricsCollector.CollectorName, collector.Name);
    }

    [Fact]
    public void AddSensorCollectors_MacOs_RegistersCollectorInfrastructure()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddSensorCollectors(new CollectorOptions(), linux: false, windows: false, macOs: true);

        // The collector is DI-constructible, so its seams are registered as singletons.
        // Resolving them is safe on any OS (the probe's constructor is libc-free — the
        // geteuid call sits behind its OS gate; the process runner is plain Process).
        var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<CollectorOptions>());

        var processRunner = provider.GetRequiredService<IProcessRunner>();
        Assert.IsType<ProcessRunner>(processRunner);
        Assert.Same(processRunner, provider.GetRequiredService<IProcessRunner>()); // singleton

        var rootAccess = provider.GetRequiredService<IRootAccessProbe>();
        Assert.IsType<RootAccessProbe>(rootAccess);
        Assert.Same(rootAccess, provider.GetRequiredService<IRootAccessProbe>()); // singleton
    }

    [Fact]
    public void AddSensorCollectors_MacOs_FakeOn_FakeAndPowerMetricsCoexist()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddSensorCollectors(new CollectorOptions { FakeHardware = true }, linux: false, windows: false, macOs: true);

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        Assert.Equal(2, collectors.Count);
        Assert.Contains(collectors, collector => collector is FakeHardwareCollector);
        Assert.Contains(collectors, collector => collector is PowerMetricsCollector);
    }

    [Fact]
    public void AddSensorCollectors_MacOs_CalledTwice_StaysIdempotent()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var options = new CollectorOptions();

        services.AddSensorCollectors(options, linux: false, windows: false, macOs: true);
        services.AddSensorCollectors(options, linux: false, windows: false, macOs: true);

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        Assert.Single(collectors); // TryAddEnumerable dedupes per implementation type
    }

    [Fact]
    public void AddSensorCollectors_AllPlatformFlagsSet_EveryPlatformCollectorCoexists()
    {
        // The seam flags are independent (tickets #3 + #11 + #12): a machine that is
        // Linux, Windows AND macOS at once is impossible, but the seam must register
        // every flagged platform's collectors alongside each other and the fake one.
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddSensorCollectors(
            new CollectorOptions { FakeHardware = true },
            linux: true,
            windows: true,
            macOs: true);

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        Assert.Equal(
            ["fake", "gpu", "hwmon", "lhm", "powermetrics", "rapl"],
            collectors.Select(collector => collector.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AddSensorCollectors_NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(
            () => ServiceCollectionExtensions.AddSensorCollectors(null!, new CollectorOptions(), linux: false, windows: false, macOs: true));
        Assert.Throws<ArgumentNullException>(
            () => new ServiceCollection().AddSensorCollectors(null!, linux: false, windows: false, macOs: true));
    }
}
