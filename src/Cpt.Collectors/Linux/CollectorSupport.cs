using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Microsoft.Extensions.Logging;

namespace Cpt.Collectors.Linux;

/// <summary>
/// Level-1 filtering helper shared by the Linux collectors (ticket #3): whether a component
/// group is enabled in <c>collector.components</c>. Mirrors the loader's default semantics —
/// groups missing from the parsed config are filled in with the defaults (enabled), so a
/// missing key here also means enabled.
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
/// collector instance (ticket #3 requirement: persistent conditions — missing sysfs trees,
/// unreadable counters, unavailable tools — must not spam the log every sampling cycle;
/// collectors are DI singletons, so "per instance" is "per process"). Read failures that
/// callers want reported but deduplicated go through here; per-sensor skips stay silent or
/// use a path-scoped condition key.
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