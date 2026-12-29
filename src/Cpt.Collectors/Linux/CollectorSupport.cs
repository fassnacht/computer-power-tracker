using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Microsoft.Extensions.Logging;

namespace Cpt.Collectors.Linux;

/// <summary>
/// Level-1 filtering helper shared by the platform collectors (ticket #3, reused by the
/// Windows LHM collector in ticket #11): whether a component group is enabled in
/// <c>collector.components</c>. Mirrors the loader's default semantics — groups missing
/// from the parsed config are filled in with the defaults (enabled), so a missing key
/// here also means enabled.
/// </summary>
internal static class ComponentToggles
{
    /// <summary>Whether sensors of <paramref name="group"/> should be collected.</summary>
    public static bool IsEnabled(CollectorOptions options, ComponentGroup group)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.Components is not { } components)
        {
            return true;
        }

        return !components.TryGetValue(group.ToKey(), out var toggle) || toggle.Enabled;
    }
}

/// <summary>
/// Debug logger that emits each distinct <paramref name="conditionKey"/> at most once per
/// collector instance (ticket #3 requirement, reused by the Windows LHM collector in
/// ticket #11: persistent conditions — missing sysfs trees, unreadable counters,
/// unavailable tools/monitors — must not spam the log every sampling cycle; collectors are
/// DI singletons, so "per instance" is "per process"). Read failures that callers want
/// reported but deduplicated go through here; per-sensor skips stay silent or use a
/// path-scoped condition key.
/// </summary>
internal sealed class DebugOnceLogger
{
    private readonly ILogger _logger;
    private readonly HashSet<string> _loggedConditions = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    public DebugOnceLogger(ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <summary>
    /// Logs <paramref name="message"/> (Serilog template + args, formatted only when debug is
    /// enabled) the first time <paramref name="conditionKey"/> is seen; later calls are no-ops.
    /// </summary>
    public void Log(string conditionKey, string message, params object[] args)
    {
        ArgumentException.ThrowIfNullOrEmpty(conditionKey);

        lock (_lock)
        {
            if (!_loggedConditions.Add(conditionKey))
            {
                return;
            }
        }

        _logger.LogDebug(message, args);
    }
}

/// <summary>
/// Warning-level sibling of <see cref="DebugOnceLogger"/> (ticket #53): emits each distinct
/// <paramref name="conditionKey"/> at most once per collector instance (collectors are DI
/// singletons, so "per instance" is "per process") — same dedup policy, but at
/// <see cref="LogLevel.Warning"/>. For conditions the operator must see without debug
/// logging (e.g. a missing kernel driver that makes LibreHardwareMonitor fabricate sensor
/// readings): the Debug-once policy would hide them, and a per-cycle Warning would spam.
/// </summary>
internal sealed class WarningOnceLogger
{
    private readonly ILogger _logger;
    private readonly HashSet<string> _loggedConditions = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    public WarningOnceLogger(ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <summary>
    /// Logs <paramref name="message"/> (Serilog template + args, formatted only when warning
    /// is enabled) the first time <paramref name="conditionKey"/> is seen; later calls are
    /// no-ops.
    /// </summary>
    public void Log(string conditionKey, string message, params object[] args)
    {
        ArgumentException.ThrowIfNullOrEmpty(conditionKey);

        lock (_lock)
        {
            if (!_loggedConditions.Add(conditionKey))
            {
                return;
            }
        }

        _logger.LogWarning(message, args);
    }
}

/// <summary>Shared sysfs device-name checks (deduplicated between the hwmon and gpu collectors, review n2).</summary>
internal static class SysFsDeviceNames
{
    /// <summary><c>hwmon0</c>, <c>hwmon12</c>, … — nothing else lives in the hwmon class (and only such devices hang under a GPU card).</summary>
    public static bool IsHwmonDeviceName(string name) =>
        name.Length > "hwmon".Length
        && name.StartsWith("hwmon", StringComparison.Ordinal)
        && name["hwmon".Length..].All(char.IsAsciiDigit);
}

/// <summary>Multiplicative scaling from sysfs units to <see cref="SensorType"/> units (shared between the collectors, review n6).</summary>
internal static class SysFsScales
{
    /// <summary>Milli-units → base units: millivolts → V, milliamperes → A (the computed-power pairing; ticket #45 cut the temperature/fan emission that also used this scale).</summary>
    public const double Milli = 1.0 / 1_000.0;

    /// <summary>Micro-units → base units: microwatts → W.</summary>
    public const double Micro = 1.0 / 1_000_000.0;
}
