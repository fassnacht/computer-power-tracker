namespace Cpt.Core.Configuration;

/// <summary>
/// Sensor aliases (YAML top-level section <c>aliases</c>, ticket #83): maps existing
/// hardware sensors — by <b>exact sensor key</b> (no globs, no patterns) — to fixed
/// formula-part names, strictly <b>1:1</b> in both directions (one key maps to at
/// most one part; one part takes at most one key — no summing; what isn't mapped is
/// not used).
/// <para>
/// The formula itself is fixed in code (ticket #86) — the config only maps sensors
/// into its parts; everything else in the overall estimate comes from the
/// <c>estimation:</c> section (fixed watts). Aliases are <b>additive</b>: a sensor
/// keeps its own key, MQTT topic and Home Assistant identity — aliasing never
/// renames or removes a sensor.
/// </para>
/// <para>
/// <b>Cpu-gated overall (ticket #116):</b> <c>cpu_power</c> is the MANDATORY part
/// (<see cref="RequiredParts"/>) — until it resolves, no overall is published.
/// Every other part is OPTIONAL: an unresolved optional part is EXCLUDED from the
/// formula's measured sum (contributes 0 W) instead of blocking the overall.
/// </para>
/// <para>
/// <b>Validated at config load</b> (precision bar #67 — no silent typos): an unknown
/// target part name and a part mapped by more than one sensor key are config errors;
/// a sensor key mapped twice is rejected by the YAML parser (mapping keys are unique).
/// Whether a mapped key actually <b>exists on this machine</b> is deliberately
/// <b>not</b> a load-time concern — a config written for one machine can run on
/// another, and an unresolved key is a runtime data condition surfaced by #85
/// (visibility) and #87 (formula wire-up), not a config error.
/// </para>
/// </summary>
public static class SensorAliases
{
    /// <summary>
    /// The fixed formula parts a sensor can be aliased to (ticket #83/#86). An unknown
    /// target name is a config error at load; the list is fixed in code — there is no
    /// formula creation in YAML.
    /// </summary>
    public static IReadOnlyList<string> KnownParts { get; } =
    [
        "cpu_power",
        "gpu_power",
    ];

    /// <summary>
    /// The MANDATORY formula parts (ticket #116 — cpu-gated overall): the overall
    /// estimate is published only while EVERY mandatory part resolves.
    /// <c>cpu_power</c> is mandatory — the machine's baseline draw; a total without
    /// it would be a fabrication (#53 discipline). Every other known part is
    /// OPTIONAL: an unresolved optional part is EXCLUDED from the measured sum
    /// (contributes 0 W — "what isn't mapped isn't used" stays true, it just no
    /// longer blocks the overall) and warns once instead (#116). The list is fixed
    /// in code like the parts themselves (#86) — there is no formula creation in
    /// YAML.
    /// </summary>
    public static IReadOnlyList<string> RequiredParts { get; } =
    [
        "cpu_power",
    ];
}
