using Cpt.Collectors.Linux;
using Cpt.Core.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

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
    /// Selection: <c>collector.fake_hardware: true</c> registers the
    /// <see cref="FakeHardwareCollector"/>; on Linux the real hardware collectors from
    /// ticket #3 (RAPL, hwmon, GPU) are registered alongside. On macOS/Windows the platform
    /// registration is a no-op (Windows LHM lands with ticket #11), so a non-fake run there
    /// simply has no collectors registered.
    /// </para>
    /// </summary>
    public static IServiceCollection AddSensorCollectors(this IServiceCollection services, CollectorOptions collectorOptions) =>
        AddSensorCollectors(services, collectorOptions, linux: OperatingSystem.IsLinux());

    /// <summary>
    /// Test seam: explicit platform flag instead of <see cref="OperatingSystem.IsLinux"/>, so
    /// the Linux registration path can be verified on any OS (the public overload delegates
    /// here with the real platform check).
    /// </summary>
    internal static IServiceCollection AddSensorCollectors(this IServiceCollection services, CollectorOptions collectorOptions, bool linux)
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

        if (linux)
        {
            // Ticket #3: real hardware collectors for Linux sysfs. Registered Linux-only —
            // on other platforms this block is skipped entirely (no-op), keeping the existing
            // behavior/tests unchanged. Each collector degrades gracefully when its sources
            // are absent (containers/VMs without sensors).
            //
            // The collectors are DI-constructible (TryAddEnumerable needs a concrete
            // implementation type to dedupe on — factory descriptors are rejected), so their
            // infrastructure dependencies are registered here as singletons too.
            services.TryAddSingleton(collectorOptions);
            services.TryAddSingleton(_ => new SysFsReader());
            services.TryAddSingleton<IProcessRunner, ProcessRunner>();
            services.TryAddSingleton(_ => TimeProvider.System);

            services.TryAddEnumerable(ServiceDescriptor.Singleton<ISensorCollector, RaplCollector>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<ISensorCollector, HwmonCollector>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<ISensorCollector, GpuCollector>());

            // Known overlap (accepted, review m2): with fake_hardware: true on a machine with
            // real GPUs, the fake collector and GpuCollector emit the same gpu-0.* roles — the
            // host then warns about duplicate keys. Demo mode + real hardware is an edge case;
            // the fake collector's key space is deliberately not renamed (see GpuCollector).
        }

        // TODO(ticket #11): register Windows collectors (LibreHardwareMonitor).

        return services;
    }
}
