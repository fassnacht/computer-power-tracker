namespace Cpt.Core.Sensors;

/// <summary>
/// Logical hardware component groups. The set of groups mirrors the <c>collector.components</c>
/// section of the configuration (see <c>CollectorOptions.DefaultComponentNames</c>); the
/// normalized keys returned by <see cref="ComponentGroupExtensions.ToKey"/> are the YAML names.
/// <para>
/// <b>Power only (ticket #45):</b> the groups that existed solely for non-power telemetry are
/// gone — <c>memory</c> (no power source exists: LHM's DIMM sensors are temperature-only,
/// hwmon's memory-adjacent chips map to cpu/motherboard/storage, RAPL's dram channel would
/// belong to cpu), <c>fans</c>, <c>voltages</c> and <c>temperatures</c> (cross-component
/// groups for quantities the product no longer collects). The remaining groups are exactly
/// the ones a power sensor can land in: cpu (RAPL package/core), gpu (amdgpu/nvidia-smi),
/// motherboard (Super I/O/hwmon power channels — the D1 dedup context), storage (nvme
/// power) and system (the macOS whole-system power sensor, ticket #118). Config files
/// that still carry the removed keys are inert: the loader warns "unknown configuration
/// key 'collector.components.{key}' (ignored)" and drops them.
/// </para>
/// </summary>
public enum ComponentGroup
{
    /// <summary>
    /// Invalid/unknown sentinel. Always the <c>default</c> value of the enum, so a failed
    /// parse can be distinguished from a real group (e.g. by <see cref="ComponentGroupExtensions.TryParseKey"/>).
    /// </summary>
    None = 0,

    /// <summary>CPU power sensors (RAPL package/core).</summary>
    Cpu,

    /// <summary>Discrete GPU power sensors (amdgpu hwmon, nvidia-smi).</summary>
    Gpu,

    /// <summary>Motherboard power sensors (hwmon/Super I/O power channels).</summary>
    Motherboard,

    /// <summary>Storage device power sensors (NVMe/SATA).</summary>
    Storage,

    /// <summary>
    /// Whole-system power sensors (ticket #118, macOS first): the machine's total power
    /// draw — battery discharge on battery, wall input on AC. One instance per machine
    /// (index 0), key <c>system-0.system_power</c>.
    /// </summary>
    System,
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
        [ComponentGroup.Storage] = "storage",
        [ComponentGroup.System] = "system",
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
