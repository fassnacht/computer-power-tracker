using Cpt.Collectors;
using Cpt.Collectors.Linux;
using Cpt.Collectors.macOS;
using Cpt.Core.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Cpt.Tests.Collectors.macOS;

/// <summary>
/// macOS-only registration of the ticket #12 (powermetrics) and ticket #118 (systempower)
/// collectors via the internal platform seam
/// (<c>AddSensorCollectors(options, linux: …, windows: …, macOs: …)</c>): the flags replace
/// <see cref="OperatingSystem.IsMacOS"/> so the macOS path is verifiable on any OS (CI
/// runs ubuntu + Windows — the macOS registration would never execute there otherwise).
/// Resolving the registration on a non-macOS machine is safe by design: the
/// production <see cref="RootAccessProbe"/> constructor is libc-free (the geteuid call
/// sits behind its OS gate — the WmiSystemInfo pattern, ticket #36), the
/// <see cref="ProcessRunner"/> is plain <see cref="System.Diagnostics.Process"/>, and the
/// collector constructors only store references. The public overload's real-platform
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
    public void AddSensorCollectors_MacOs_FakeOff_RegistersTheMacOsCollectors()
    {
        var services = new ServiceCollection();
        services.AddLogging(); // the collectors resolve ILogger<T> through DI

        services.AddSensorCollectors(new CollectorOptions { FakeHardware = false }, linux: false, windows: false, macOs: true);

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        // Tickets #12 + #118: powermetrics (cpu/gpu, root-gated) AND systempower
        // (whole-system, unprivileged ioreg).
        Assert.Equal(2, collectors.Count);
        Assert.Contains(collectors, collector => collector is PowerMetricsCollector);
        Assert.Contains(collectors, collector => collector is SystemPowerCollector);
        Assert.Equal(
            ["powermetrics", "systempower"],
            collectors.Select(collector => collector.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AddSensorCollectors_MacOs_RegistersCollectorInfrastructure()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddSensorCollectors(new CollectorOptions(), linux: false, windows: false, macOs: true);

        // The collectors are DI-constructible, so their seams are registered as singletons.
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

        // Both macOS collectors resolve (SystemPowerCollector needs options + the process
        // runner — the SAME singleton; it has no root-probe dependency: ioreg is
        // unprivileged, #118).
        Assert.NotNull(provider.GetServices<ISensorCollector>().Single(collector => collector is PowerMetricsCollector));
        Assert.NotNull(provider.GetServices<ISensorCollector>().Single(collector => collector is SystemPowerCollector));
    }

    [Fact]
    public void AddSensorCollectors_MacOs_FakeOn_FakeAndTheMacOsCollectorsCoexist()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddSensorCollectors(new CollectorOptions { FakeHardware = true }, linux: false, windows: false, macOs: true);

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        Assert.Equal(3, collectors.Count);
        Assert.Contains(collectors, collector => collector is FakeHardwareCollector);
        Assert.Contains(collectors, collector => collector is PowerMetricsCollector);
        Assert.Contains(collectors, collector => collector is SystemPowerCollector);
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
        Assert.Equal(2, collectors.Count); // TryAddEnumerable dedupes per implementation type
        Assert.Equal(
            ["powermetrics", "systempower"],
            collectors.Select(collector => collector.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AddSensorCollectors_AllPlatformFlagsSet_EveryPlatformCollectorCoexists()
    {
        // The seam flags are independent (tickets #3 + #11 + #12 + #118): a machine that
        // is Linux, Windows AND macOS at once is impossible, but the seam must register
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
            ["fake", "gpu", "hwmon", "lhm", "powermetrics", "rapl", "systempower"],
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
