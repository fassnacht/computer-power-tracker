using System.ComponentModel.DataAnnotations;

namespace Cpt.Core.Configuration;

/// <summary>
/// Total power estimation settings (YAML section <c>estimation</c>). The overall is a
/// FIXED formula in code (tickets #86/#87): the ONE sensor mapped to each formula part
/// (<c>aliases</c> config) sums into the measured parts, divided by the VRM efficiency,
/// plus the fixed watts — published as <c>calculated.system.overall</c> only when EVERY
/// part resolves (an unresolved part publishes nothing + warns; #53 discipline).
/// </summary>
public sealed class EstimationOptions
{
    /// <summary>Fixed watt estimates for components without sensors (YAML <c>fixed_watts</c> map).</summary>
    public static IReadOnlyDictionary<string, double> DefaultFixedWatts { get; } =
        new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["ram"] = 5,
            ["storage"] = 3,
            ["fans"] = 4,
            ["usb_peripherals"] = 2,
        };

    /// <summary>Whether the total power estimation is enabled.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Voltage regulator module efficiency: measured power is drawn after losses,
    /// so estimated wall draw = measured / vrm_efficiency (plus fixed watts).
    /// Must be &gt; 0 (a zero would cause division by zero) and &lt;= 1.
    /// </summary>
    [Range(typeof(double), "0.000001", "1.0", ErrorMessage = "estimation.vrm_efficiency must be > 0 and <= 1.")]
    public double VrmEfficiency { get; set; } = 0.9;

    /// <summary>
    /// Fixed watt estimates per component (watts). Components missing from a parsed
    /// config are filled in with the defaults; set a component to 0 to disable it.
    /// </summary>
    public Dictionary<string, double> FixedWatts { get; set; } = CreateDefaultFixedWatts();

    /// <summary>Creates the default fixed-watt map.</summary>
    public static Dictionary<string, double> CreateDefaultFixedWatts() =>
        new(DefaultFixedWatts.ToDictionary(pair => pair.Key, pair => pair.Value));
}
