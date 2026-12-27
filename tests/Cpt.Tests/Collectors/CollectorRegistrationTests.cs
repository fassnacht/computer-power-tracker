using Cpt.Collectors;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cpt.Tests.Collectors;

/// <summary>
/// DI registration of collectors via <c>AddSensorCollectors</c> (ticket #2 review M1/m5a):
/// fake-on registers exactly one collector, fake-off registers none, repeated calls stay
/// idempotent, and distinct collector implementations coexist (registration must not cap
/// the list at one — ticket #3 registers RAPL + hwmon alongside the fake collector).
/// </summary>
public class CollectorRegistrationTests
{
    [Fact]
    public void AddSensorCollectors_FakeOn_RegistersExactlyTheFakeCollector()
    {
        var services = new ServiceCollection();

        services.AddSensorCollectors(new CollectorOptions { FakeHardware = true });

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        var collector = Assert.Single(collectors);
        Assert.IsType<FakeHardwareCollector>(collector);
        Assert.Equal(FakeHardwareCollector.CollectorName, collector.Name);
    }

    [Fact]
    public void AddSensorCollectors_FakeOff_RegistersNoCollectors()
    {
        var services = new ServiceCollection();

        services.AddSensorCollectors(new CollectorOptions { FakeHardware = false });

        Assert.Empty(services.BuildServiceProvider().GetServices<ISensorCollector>());
    }

    [Fact]
    public void AddSensorCollectors_CalledTwice_StaysIdempotent()
    {
        var services = new ServiceCollection();
        var options = new CollectorOptions { FakeHardware = true };

        services.AddSensorCollectors(options);
        services.AddSensorCollectors(options);

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        Assert.Single(collectors);
    }

    [Fact]
    public void AddSensorCollectors_DistinctImplementationTypes_Coexist()
    {
        // Guards M1: TryAddEnumerable dedupes per implementation type but must NOT cap the
        // ISensorCollector list at one — a second, distinct collector (e.g. RAPL/hwmon from
        // ticket #3) has to register alongside the fake one.
        var services = new ServiceCollection();

        services.AddSensorCollectors(new CollectorOptions { FakeHardware = true });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISensorCollector, StubCollector>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISensorCollector, StubCollector>()); // duplicate stub: deduped

        var collectors = services.BuildServiceProvider().GetServices<ISensorCollector>().ToList();
        Assert.Equal(2, collectors.Count);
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
