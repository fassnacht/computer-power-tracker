using Cpt.Collectors;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cpt.Tests.Collectors;

/// <summary>
/// DI registration of collectors via <c>AddSensorCollectors</c> (ticket #2 review M1/m5a):
/// fake-on registers the fake collector, fake-off registers no collectors on non-Linux
/// platforms, repeated calls stay idempotent, and distinct collector implementations coexist
/// (registration must not cap the list at one — ticket #3 registers RAPL + hwmon + GPU
/// alongside the fake collector, Linux only; the platform-specific expectations live in
/// <c>LinuxCollectorRegistrationTests</c>).
/// </summary>
public class CollectorRegistrationTests
{
    [Fact]
    public void AddSensorCollectors_FakeOn_RegistersTheFakeCollector_PlusPlatformCollectors()
    {
        var services = new ServiceCollection();
        services.AddLogging(); // platform collectors (Linux) resolve ILogger<T> through DI

        services.AddSensorCollectors(new CollectorOptions { FakeHardware = true });

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        var fake = Assert.Single(collectors, collector => collector is FakeHardwareCollector);
        Assert.Equal(FakeHardwareCollector.CollectorName, fake.Name);

        // Ticket #3: on Linux the real collectors (RAPL, hwmon, GPU) register alongside the
        // fake one; on macOS/Windows platform registration is a no-op.
        var expectedPlatformCollectors = OperatingSystem.IsLinux() ? 3 : 0;
        Assert.Equal(1 + expectedPlatformCollectors, collectors.Count);
    }

    [Fact]
    public void AddSensorCollectors_FakeOff_RegistersPlatformCollectors_OnLinuxOnly()
    {
        var services = new ServiceCollection();
        services.AddLogging(); // platform collectors (Linux) resolve ILogger<T> through DI

        services.AddSensorCollectors(new CollectorOptions { FakeHardware = false });

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        if (OperatingSystem.IsLinux())
        {
            // Ticket #3: RAPL + hwmon + GPU on Linux.
            Assert.Equal(
                ["gpu", "hwmon", "rapl"],
                collectors.Select(collector => collector.Name).Order(StringComparer.Ordinal));
        }
        else
        {
            Assert.Empty(collectors);
        }
    }

    [Fact]
    public void AddSensorCollectors_CalledTwice_StaysIdempotent()
    {
        var services = new ServiceCollection();
        services.AddLogging(); // platform collectors (Linux) resolve ILogger<T> through DI
        var options = new CollectorOptions { FakeHardware = true };

        services.AddSensorCollectors(options);
        services.AddSensorCollectors(options);

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        var expectedPlatformCollectors = OperatingSystem.IsLinux() ? 3 : 0; // ticket #3
        Assert.Equal(1 + expectedPlatformCollectors, collectors.Count);
    }

    [Fact]
    public void AddSensorCollectors_DistinctImplementationTypes_Coexist()
    {
        // Guards M1: TryAddEnumerable dedupes per implementation type but must NOT cap the
        // ISensorCollector list at one — a second, distinct collector (e.g. RAPL/hwmon from
        // ticket #3) has to register alongside the fake one.
        var services = new ServiceCollection();
        services.AddLogging(); // platform collectors (Linux) resolve ILogger<T> through DI

        services.AddSensorCollectors(new CollectorOptions { FakeHardware = true });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISensorCollector, StubCollector>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISensorCollector, StubCollector>()); // duplicate stub: deduped

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        var expectedPlatformCollectors = OperatingSystem.IsLinux() ? 3 : 0; // ticket #3
        Assert.Equal(2 + expectedPlatformCollectors, collectors.Count);
        Assert.Contains(collectors, c => c is FakeHardwareCollector);
        Assert.Contains(collectors, c => c is StubCollector);
    }

    [Fact]
    public void AddSensorCollectors_NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(
            () => ServiceCollectionExtensions.AddSensorCollectors(null!, new CollectorOptions()));
        Assert.Throws<ArgumentNullException>(
            () => new ServiceCollection().AddSensorCollectors(null!));
    }

    /// <summary>Minimal stand-in for a future platform collector (RAPL/hwmon/LHM).</summary>
    private sealed class StubCollector : ISensorCollector
    {
        public string Name => "stub";

        public Task<IReadOnlyList<HardwareSensor>> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<HardwareSensor>>([]);
    }
}
