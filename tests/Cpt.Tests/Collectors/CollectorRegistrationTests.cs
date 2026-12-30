using Cpt.Collectors;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cpt.Tests.Collectors;

/// <summary>
/// DI registration of collectors via <c>AddSensorCollectors</c> (ticket #2 review M1/m5a):
/// fake-on registers the fake collector, fake-off registers no collectors on platforms
/// without real-hardware collectors, repeated calls stay idempotent, and distinct
/// collector implementations coexist (registration must not cap the list at one —
/// ticket #3 registers RAPL + hwmon + GPU on Linux, ticket #11 registers LHM on
/// Windows, ticket #12 registers powermetrics on macOS; the platform-specific
/// expectations live in
/// <c>LinuxCollectorRegistrationTests</c>/<c>WindowsCollectorRegistrationTests</c>/<c>MacOsCollectorRegistrationTests</c>).
/// </summary>
public class CollectorRegistrationTests
{
    /// <summary>
    /// Number of real-hardware collectors the public overload registers on the current
    /// OS: ticket #3 (RAPL, hwmon, GPU) on Linux, ticket #11 (LHM) on Windows, tickets
    /// #12 + #118 (powermetrics, systempower) on macOS, none elsewhere.
    /// </summary>
    private static int ExpectedPlatformCollectors =>
        (OperatingSystem.IsLinux() ? 3 : 0) + (OperatingSystem.IsWindows() ? 1 : 0) + (OperatingSystem.IsMacOS() ? 2 : 0);

    [Fact]
    public void AddSensorCollectors_FakeOn_RegistersTheFakeCollector_PlusPlatformCollectors()
    {
        var services = new ServiceCollection();
        services.AddLogging(); // platform collectors (Linux/Windows) resolve ILogger<T> through DI

        services.AddSensorCollectors(new CollectorOptions { FakeHardware = true });

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        var fake = Assert.Single(collectors, collector => collector is FakeHardwareCollector);
        Assert.Equal(FakeHardwareCollector.CollectorName, fake.Name);

        // Ticket #3/#11/#12: on Linux the real collectors (RAPL, hwmon, GPU) register
        // alongside the fake one, on Windows the LHM collector does, on macOS the
        // powermetrics collector does.
        Assert.Equal(1 + ExpectedPlatformCollectors, collectors.Count);
    }

    [Fact]
    public void AddSensorCollectors_FakeOff_RegistersPlatformCollectors_PerPlatform()
    {
        var services = new ServiceCollection();
        services.AddLogging(); // platform collectors (Linux/Windows) resolve ILogger<T> through DI

        services.AddSensorCollectors(new CollectorOptions { FakeHardware = false });

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        if (OperatingSystem.IsLinux())
        {
            // Ticket #3: RAPL + hwmon + GPU on Linux.
            Assert.Equal(
                ["gpu", "hwmon", "rapl"],
                collectors.Select(collector => collector.Name).Order(StringComparer.Ordinal));
        }
        else if (OperatingSystem.IsWindows())
        {
            // Ticket #11: the LibreHardwareMonitor collector on Windows.
            Assert.Equal(["lhm"], collectors.Select(collector => collector.Name));
        }
        else if (OperatingSystem.IsMacOS())
        {
            // Tickets #12 + #118: the powermetrics (cpu/gpu) and systempower
            // (whole-system) collectors on macOS.
            Assert.Equal(
                ["powermetrics", "systempower"],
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
        services.AddLogging(); // platform collectors (Linux/Windows) resolve ILogger<T> through DI
        var options = new CollectorOptions { FakeHardware = true };

        services.AddSensorCollectors(options);
        services.AddSensorCollectors(options);

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        Assert.Equal(1 + ExpectedPlatformCollectors, collectors.Count); // ticket #3/#11/#12
    }

    [Fact]
    public void AddSensorCollectors_DistinctImplementationTypes_Coexist()
    {
        // Guards M1: TryAddEnumerable dedupes per implementation type but must NOT cap the
        // ISensorCollector list at one — a second, distinct collector (e.g. RAPL/hwmon from
        // ticket #3, LHM from ticket #11) has to register alongside the fake one.
        var services = new ServiceCollection();
        services.AddLogging(); // platform collectors (Linux/Windows) resolve ILogger<T> through DI

        services.AddSensorCollectors(new CollectorOptions { FakeHardware = true });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISensorCollector, StubCollector>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISensorCollector, StubCollector>()); // duplicate stub: deduped

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        Assert.Equal(2 + ExpectedPlatformCollectors, collectors.Count); // ticket #3/#11/#12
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

        public Task<IReadOnlyList<SensorSample>> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SensorSample>>([]);
    }
}
