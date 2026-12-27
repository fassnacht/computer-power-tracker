namespace Cpt.Core.Sensors;

/// <summary>
/// Logical hardware component groups. The set of groups mirrors the <c>collector.components</c>
/// section of the configuration (see <c>CollectorOptions.DefaultComponentNames</c>); the
/// normalized keys returned by <see cref="ComponentGroupExtensions.ToKey"/> are the YAML names.
/// </summary>
public enum ComponentGroup
{
    /// <summary>
    /// Invalid/unknown sentinel. Always the <c>default</c> value of the enum, so a failed
    /// parse can be distinguished from a real group (e.g. by <see cref="ComponentGroupExtensions.TryParseKey"/>).
    /// </summary>
    None = 0,

    /// <summary>CPU package/core power, temperature and voltage sensors.</summary>
    Cpu,

    /// <summary>Discrete GPU sensors (power, temperature, fan).</summary>
    Gpu,

    /// <summary>Motherboard sensors (hwmon/WMI: temperatures, VRM, chipset).</summary>
    Motherboard,

    /// <summary>Memory modules (e.g. DIMM temperature sensors).</summary>
    Memory,

    /// <summary>Storage devices (NVMe/SATA temperature and power).</summary>
    Storage,

    /// <summary>Fan speed sensors across all components.</summary>
    Fans,

    /// <summary>Voltage rails (e.g. +12 V, +5 V, +3.3 V, VCCIN, CPU core).</summary>
    Voltages,

    /// <summary>Generic system/motherboard-wide temperature inputs.</summary>
    Temperatures,
}

/// <summary>
/// Normalized key (de)serialization for <see cref="ComponentGroup"/>. Keys are the stable,
/// lowercase names used in configuration and sensor keys (e.g. <c>cpu</c>, <c>motherboard</c>).
/// </summary>
public static class ComponentGroupExtensions
{
    private static readonly Dictionary<ComponentGroup, string> Keys = new()
    {
        [ComponentGroup.Cpu] = "cpu",
        [ComponentGroup.Gpu] = "gpu",
        [ComponentGroup.Motherboard] = "motherboard",
        [ComponentGroup.Memory] = "memory",
        [ComponentGroup.Storage] = "storage",
        [ComponentGroup.Fans] = "fans",
        [ComponentGroup.Voltages] = "voltages",
        [ComponentGroup.Temperatures] = "temperatures",
    };

    private static readonly Dictionary<string, ComponentGroup> ByKey =
        Keys.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);

    /// <summary>
    /// All valid component groups (excludes the <see cref="ComponentGroup.None"/> sentinel).
    /// </summary>
    public static IReadOnlyList<ComponentGroup> All { get; } =
        Enum.GetValues<ComponentGroup>().Where(group => group != ComponentGroup.None).ToArray();

    /// <summary>
    /// The normalized key of the group (e.g. <c>cpu</c>). Keys are stable across runs and
    /// reboots and are used in configuration files and sensor keys.
    /// </summary>
    public static string ToKey(this ComponentGroup group) => Keys[group];

    /// <summary>
    /// Parses a normalized key. Matching is case-sensitive (keys are lowercase by convention).
    /// On failure, <paramref name="group"/> is set to <see cref="ComponentGroup.None"/>.
    /// </summary>
    public static bool TryParseKey(string? key, out ComponentGroup group)
    {
        if (key is not null && ByKey.TryGetValue(key, out group))
        {
            return true;
        }

        group = ComponentGroup.None;
        return false;
    }
}
