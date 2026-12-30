using Cpt.Collectors.Linux;
using Cpt.Collectors.macOS;
using Cpt.Collectors.Windows;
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
    /// ticket #3 (RAPL, hwmon, GPU) are registered alongside, on Windows the
    /// LibreHardwareMonitor collector from ticket #11, and on macOS the powermetrics
    /// collector from ticket #12. On other platforms the platform registration is a
    /// no-op, so a non-fake run there simply has no collectors registered.
    /// </para>
    /// </summary>
    public static IServiceCollection AddSensorCollectors(this IServiceCollection services, CollectorOptions collectorOptions) =>
        AddSensorCollectors(
            services,
            collectorOptions,
            linux: OperatingSystem.IsLinux(),
            windows: OperatingSystem.IsWindows(),
            macOs: OperatingSystem.IsMacOS());

    /// <summary>
    /// Test seam: explicit platform flags instead of <see cref="OperatingSystem"/>
    /// checks, so each platform registration path can be verified on any OS (the public
    /// overload delegates here with the real platform checks). <paramref name="windows"/>
    /// and <paramref name="macOs"/> default to <c>false</c> so existing seam calls stay
    /// unchanged; each platform path is exercised by passing its flag explicitly.
    /// </summary>
    internal static IServiceCollection AddSensorCollectors(
        this IServiceCollection services,
        CollectorOptions collectorOptions,
        bool linux,
        bool windows = false,
        bool macOs = false)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(collectorOptions);

        if (collectorOptions.FakeHardware)
        {
            // TryAddEnumerable (not TryAddSingleton): dedupes per implementation type, so
            // repeated calls stay idempotent while distinct collectors (fake + RAPL + hwmon
            // from ticket #3 + LHM from ticket #11) can all register as ISensorCollector.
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

        if (windows)
        {
            // Ticket #11: the LibreHardwareMonitor collector for Windows hardware sensors.
            // Registered Windows-only (the public overload gates on OperatingSystem.IsWindows;
            // the release matrix ships win-x64, which is also the only RID family the LHM
            // package carries implementations for). The collector degrades gracefully on
            // VMs/non-admin accounts: unavailable sensor groups are logged once at Debug.
            //
            // LhmHardwareMonitor's constructor is LHM-free (all LibreHardwareMonitorLib type
            // access lives behind its OperatingSystem.IsWindows gate — the assembly cannot
            // even load off-Windows), so resolving this registration is safe on every OS;
            // only opening/reading the monitor touches real hardware.
            services.TryAddSingleton(collectorOptions);
            services.TryAddSingleton<IHardwareMonitor>(_ => new LhmHardwareMonitor());

            // Ticket #36: the WMI fallback seam for basic system info — consulted only when
            // the LHM monitor above cannot open (the lhm:unavailable case). Like the LHM
            // monitor, the production implementation's constructor is WMI-free (all
            // System.Management access sits behind its OperatingSystem.IsWindows gate +
            // [MethodImpl(NoInlining)] methods), so resolving it is safe on every OS too.
            services.TryAddSingleton<IWmiSystemInfo>(_ => new WmiSystemInfo());

            services.TryAddEnumerable(ServiceDescriptor.Singleton<ISensorCollector, LhmCollector>());

            // Known overlap (accepted, review m2 precedent from the Linux block): with
            // fake_hardware: true on a real Windows machine, the fake collector and
            // LhmCollector claim the same cpu-*/gpu-*/storage-* keys (ticket #45: both are
            // power-only now) — the host then warns about duplicate keys. Demo mode + real
            // hardware is an edge case; the fake collector's key space is deliberately not
            // renamed (see GpuCollector).
        }

        if (macOs)
        {
            // Ticket #12: macOS SoC power via powermetrics (CPU + GPU) — the macOS analogue
            // of RAPL (Linux, #3) and LHM (Windows, #11). Registered macOS-only (the public
            // overload gates on OperatingSystem.IsMacOS; the release matrix ships osx-arm64,
            // a mandatory leg of the release workflow). powermetrics is root-gated
            // (spike-verified: a non-root run exits with "must be invoked as the
            // superuser"), so the collector warns once per process when not elevated and
            // degrades to zero sensors — the #77/#79/#80 elevation pattern.
            //
            // Ticket #118: the whole-system power sensor (system-0.system_power) rides a
            // SECOND macOS collector — SystemPowerCollector — reading the unprivileged
            // ioreg battery facts (battery discharge / wall input). It OVERRIDES the #46
            // product decision for this source only (maintainer decision, 2026-12-30) and
            // needs NO elevation — a non-root run still delivers it. Battery sensors
            // beyond the system-power computation remain out of scope (#46 otherwise).
            //
            // The IProcessRunner/ProcessRunner seam is shared with the Linux GPU collector's
            // nvidia-smi path — the LhmCollector precedent for reusing Linux-namespace
            // infrastructure across platforms. TryAddSingleton dedupes per implementation
            // type, so a seam call with several platform flags set registers it once.
            // RootAccessProbe's constructor is libc-free (the geteuid call sits behind its
            // OperatingSystem.IsMacOS gate — the WmiSystemInfo pattern), so resolving the
            // registration off-macOS stays safe.
            services.TryAddSingleton(collectorOptions);
            services.TryAddSingleton<IProcessRunner, ProcessRunner>();
            services.TryAddSingleton<IRootAccessProbe, RootAccessProbe>();

            services.TryAddEnumerable(ServiceDescriptor.Singleton<ISensorCollector, PowerMetricsCollector>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<ISensorCollector, SystemPowerCollector>());

            // Known overlap (accepted, review m2 precedent from the Linux/Windows blocks):
            // with fake_hardware: true on a real Mac, the fake collector and
            // PowerMetricsCollector both claim the cpu-*/gpu-* groups — the roles DIFFER
            // (cpu-0.cpu_power vs cpu-0.package_power0/core_power0; gpu-0.gpu_power vs
            // gpu-0.core_power), so no duplicate-key warning fires, but an energy dashboard
            // would see both. SystemPowerCollector (#118) claims the SAME key as the fake's
            // system-0.system_power — the duplicate-key warning fires (the accepted
            // Linux/Windows fake+real behavior). Demo mode + real hardware is an edge case;
            // the fake collector's key space is deliberately not renamed (see GpuCollector).
        }

        return services;
    }
}
