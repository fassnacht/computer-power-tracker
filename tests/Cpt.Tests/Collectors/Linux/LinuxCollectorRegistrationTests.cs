using Cpt.Collectors;
using Cpt.Collectors.Linux;
using Cpt.Core.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cpt.Tests.Collectors.Linux;

/// <summary>
/// Linux-only registration of the ticket #3 collectors via the internal platform seam
/// (<c>AddSensorCollectors(options, linux: …)</c>): the flag replaces
/// <see cref="OperatingSystem.IsLinux"/> so the Linux path is verifiable on any OS. The
/// public overload's real-platform behavior is covered by CollectorRegistrationTests.
/// </summary>
public class LinuxCollectorRegistrationTests
{
    [Fact]
    public void AddSensorCollectors_NotLinux_FakeOff_RegistersNothing()
    {
        var services = new ServiceCollection();

        services.AddSensorCollectors(new CollectorOptions { FakeHardware = false }, linux: false);

        Assert.Empty(services.BuildServiceProvider().GetServices<ISensorCollector>());
    }

    [Fact]
    public void AddSensorCollectors_Linux_FakeOff_RegistersRaplHwmonGpu()
    {
        var services = new ServiceCollection();
        services.AddLogging(); // the collectors resolve ILogger<T> through DI

        services.AddSensorCollectors(new CollectorOptions { FakeHardware = false }, linux: true);

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        Assert.Equal(3, collectors.Count);
        Assert.Contains(collectors, collector => collector is RaplCollector);
        Assert.Contains(collectors, collector => collector is HwmonCollector);
        Assert.Contains(collectors, collector => collector is GpuCollector);
        Assert.Equal(
            ["gpu", "hwmon", "rapl"],
            collectors.Select(collector => collector.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AddSensorCollectors_Linux_FakeOn_FakeAndPlatformCollectorsCoexist()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddSensorCollectors(new CollectorOptions { FakeHardware = true }, linux: true);

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        Assert.Equal(4, collectors.Count);
        Assert.Contains(collectors, collector => collector is FakeHardwareCollector);
    }

    [Fact]
    public void AddSensorCollectors_Linux_CalledTwice_StaysIdempotent()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var options = new CollectorOptions();

        services.AddSensorCollectors(options, linux: true);
        services.AddSensorCollectors(options, linux: true);

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        Assert.Equal(3, collectors.Count); // TryAddEnumerable dedupes per implementation type
    }

    [Fact]
    public void AddSensorCollectors_Linux_RegistersCollectorInfrastructure()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddSensorCollectors(new CollectorOptions(), linux: true);

        // The collectors are DI-constructible, so their seams are registered as singletons.
        var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<SysFsReader>());
        Assert.NotNull(provider.GetRequiredService<IProcessRunner>());
        Assert.NotNull(provider.GetRequiredService<TimeProvider>());
        Assert.NotNull(provider.GetRequiredService<CollectorOptions>());
    }
}
