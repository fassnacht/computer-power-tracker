using System.ComponentModel.DataAnnotations;

namespace Cpt.Core.Configuration;

/// <summary>
/// Sensor collection settings (YAML section <c>collector</c>).
/// </summary>
public sealed class CollectorOptions
{
    /// <summary>Component group keys that are enabled by default (YAML <c>components</c> map).</summary>
    public static IReadOnlyList<string> DefaultComponentNames { get; } =
    [
        "cpu",
        "gpu",
        "motherboard",
        "storage",
        "system", // ticket #118: the macOS whole-system power sensor (system-0.system_power)
    ];

    /// <summary>Sampling interval in seconds (>= 1).</summary>
    [Range(1, int.MaxValue, ErrorMessage = "collector.interval_seconds must be at least 1.")]
    public int IntervalSeconds { get; set; } = 10;

    /// <summary>Demo/test mode: emits a deterministic set of fake sensors instead of reading hardware.</summary>
    public bool FakeHardware { get; set; }

    /// <summary>
    /// Level 1 filtering: coarse on/off toggles per component group.
    /// Component groups missing from a parsed config are filled in with the defaults (enabled).
    /// </summary>
    public Dictionary<string, ComponentToggleOptions> Components { get; set; } = CreateDefaultComponents();

    /// <summary>Level 2 filtering: per-sensor include/exclude patterns and overrides.</summary>
    public SensorFilterOptions SensorFilters { get; set; } = new();

    /// <summary>Creates the default component map: every known group enabled.</summary>
    public static Dictionary<string, ComponentToggleOptions> CreateDefaultComponents() =>
        DefaultComponentNames.ToDictionary(name => name, _ => new ComponentToggleOptions());
}

/// <summary>
/// On/off toggle for a component group (e.g. <c>collector.components.cpu.enabled</c>).
/// </summary>
public sealed class ComponentToggleOptions
{
    /// <summary>Whether sensors of this component group are collected.</summary>
    public bool Enabled { get; set; } = true;
}
