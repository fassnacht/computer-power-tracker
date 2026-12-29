using Cpt.Collectors;
using Cpt.Collectors.Windows;
using Cpt.Core.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Cpt.Tests.Collectors.Windows;

/// <summary>
/// Windows-only registration of the ticket #11 collector via the internal platform seam
/// (<c>AddSensorCollectors(options, linux: …, windows: …)</c>): the flags replace
/// <see cref="OperatingSystem.IsWindows"/> so the Windows path is verifiable on any OS.
/// Resolving the registration on a non-Windows machine is safe by design: the
/// production <see cref="LhmHardwareMonitor"/> and (ticket #36) <see cref="WmiSystemInfo"/>
/// constructors are free of their platform dependencies (all LibreHardwareMonitorLib /
/// System.Management access sits behind the respective OS gates), so no platform assembly
/// is ever loaded here. The public overload's real-platform behavior is covered by
/// <see cref="Collectors.CollectorRegistrationTests"/>.
/// </summary>
public class WindowsCollectorRegistrationTests
{
    [Fact]
    public void AddSensorCollectors_NotWindows_FakeOff_RegistersNothing()
    {
        var services = new ServiceCollection();

        services.AddSensorCollectors(new CollectorOptions { FakeHardware = false }, linux: false, windows: false);

        Assert.Empty(services.BuildServiceProvider().GetServices<ISensorCollector>());
    }

    [Fact]
    public void AddSensorCollectors_Windows_FakeOff_RegistersLhmCollector()
    {
        var services = new ServiceCollection();
        services.AddLogging(); // the collector resolves ILogger<T> through DI

        services.AddSensorCollectors(new CollectorOptions { FakeHardware = false }, linux: false, windows: true);

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        var collector = Assert.Single(collectors);
        Assert.IsType<LhmCollector>(collector);
        Assert.Equal(LhmCollector.CollectorName, collector.Name);
    }

    [Fact]
    public void AddSensorCollectors_Windows_RegistersCollectorInfrastructure()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddSensorCollectors(new CollectorOptions(), linux: false, windows: true);

        // The collector is DI-constructible, so its seams are registered as singletons.
        // Resolving the real monitor is safe on any OS (its constructor is LHM-free).
        var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<CollectorOptions>());
        var monitor = provider.GetRequiredService<IHardwareMonitor>();
        Assert.IsType<LhmHardwareMonitor>(monitor);
        Assert.Same(monitor, provider.GetRequiredService<IHardwareMonitor>()); // singleton

        // Ticket #36: the WMI fallback seam registers alongside — same safety rationale
        // (the production implementation's constructor is WMI-free: all System.Management
        // access sits behind its OS gate), so resolving it is safe on any OS too.
        var wmi = provider.GetRequiredService<IWmiSystemInfo>();
        Assert.IsType<WmiSystemInfo>(wmi);
        Assert.Same(wmi, provider.GetRequiredService<IWmiSystemInfo>()); // singleton
    }

    [Fact]
    public void AddSensorCollectors_Windows_FakeOn_FakeAndLhmCoexist()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddSensorCollectors(new CollectorOptions { FakeHardware = true }, linux: false, windows: true);

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        Assert.Equal(2, collectors.Count);
        Assert.Contains(collectors, collector => collector is FakeHardwareCollector);
        Assert.Contains(collectors, collector => collector is LhmCollector);
    }

    [Fact]
    public void AddSensorCollectors_Windows_CalledTwice_StaysIdempotent()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var options = new CollectorOptions();

        services.AddSensorCollectors(options, linux: false, windows: true);
        services.AddSensorCollectors(options, linux: false, windows: true);

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        Assert.Single(collectors); // TryAddEnumerable dedupes per implementation type
    }

    [Fact]
    public void AddSensorCollectors_BothPlatforms_AllPlatformCollectorsCoexist()
    {
        // The seam flags are independent: a machine that is both Linux and Windows is
        // impossible, but the seam must register every flagged platform's collectors
        // (ticket #3 + ticket #11) alongside each other and the fake one.
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddSensorCollectors(new CollectorOptions { FakeHardware = true }, linux: true, windows: true);

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        Assert.Equal(
            ["fake", "gpu", "hwmon", "lhm", "rapl"],
            collectors.Select(collector => collector.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AddSensorCollectors_NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(
            () => ServiceCollectionExtensions.AddSensorCollectors(null!, new CollectorOptions(), linux: false, windows: true));
        Assert.Throws<ArgumentNullException>(
            () => new ServiceCollection().AddSensorCollectors(null!, linux: false, windows: true));
    }
}
