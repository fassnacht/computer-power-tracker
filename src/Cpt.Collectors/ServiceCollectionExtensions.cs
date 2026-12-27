using Cpt.Core.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cpt.Collectors;

/// <summary>
/// DI registration helpers for sensor collectors. The host calls
/// <see cref="AddSensorCollectors"/> once at startup; collectors register themselves as
/// <see cref="ISensorCollector"/> so the host can resolve them as
/// <c>IEnumerable&lt;ISensorCollector&gt;</c> regardless of how many are active.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the collectors selected by the <paramref name="collectorOptions"/> config.
    /// <para>
    /// Current selection (ticket #2 scope): <c>collector.fake_hardware: true</c> registers the
    /// <see cref="FakeHardwareCollector"/>. Platform collectors (Linux RAPL/hwmon — ticket #3,
    /// Windows LHM — ticket #11) will be registered here per OS once they exist; until then a
    /// non-fake run simply has no collectors registered.
    /// </para>
    /// </summary>
    public static IServiceCollection AddSensorCollectors(this IServiceCollection services, CollectorOptions collectorOptions)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(collectorOptions);

        if (collectorOptions.FakeHardware)
        {
            // TryAddEnumerable (not TryAddSingleton): dedupes per implementation type, so
            // repeated calls stay idempotent while distinct collectors (fake + RAPL + hwmon
            // from ticket #3 on) can all register as ISensorCollector.
            services.TryAddEnumerable(ServiceDescriptor.Singleton<ISensorCollector, FakeHardwareCollector>());
        }

        // TODO(ticket #3): register Linux collectors (RAPL, hwmon, amdgpu/nouveau).
        // TODO(ticket #11): register Windows collectors (LibreHardwareMonitor).

        return services;
    }
}
