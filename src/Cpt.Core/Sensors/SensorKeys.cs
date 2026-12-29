using System.Globalization;
using System.Text;

namespace Cpt.Core.Sensors;

/// <summary>
/// Deterministic normalization of sensor keys.
/// <para>
/// <b>Scheme:</b> <c>&lt;component&gt;-&lt;index&gt;.&lt;role&gt;</c> — e.g.
/// <c>cpu-0.package_power0</c>, <c>gpu-0.core_power</c>, <c>motherboard-0.power1</c>.
/// </para>
/// <list type="bullet">
/// <item><description>
/// <b>component</b>: the normalized <see cref="ComponentGroup"/> key (lowercase, e.g.
/// <c>cpu</c>, <c>motherboard</c>).
/// </description></item>
/// <item><description>
/// <b>index</b>: 0-based instance number of the component (first CPU socket/GPU/motherboard
/// is <c>0</c>). <b>Instance identity lives in this segment</b>: <c>gpu-1.core_power</c> is
/// the core power sensor of GPU instance 1. Collectors assign indices by enumerating
/// physical instances in a stable order — e.g. sorted by sysfs device path on Linux, by PCI
/// bus order on Windows — never by discovery completion order.
/// </description></item>
/// <item><description>
/// <b>role</b>: a normalized slug describing <i>what</i> is measured on that instance
/// (e.g. <c>package_power0</c>, <c>core_power</c>, <c>board_power</c>; ticket #45: every
/// role describes a power quantity).
/// Roles are normalized by <see cref="SanitizeRole"/>: lowercase ASCII, <c>[a-z0-9]</c> kept,
/// every run of other characters collapsed to a single <c>_</c>, leading/trailing <c>_</c>
/// trimmed. <b>Role numbering convention:</b> role suffixes ONLY disambiguate repeated roles
/// on the SAME instance and must follow the same stable enumeration order as within the
/// index — e.g. <c>cpu-0.package_power0</c> and <c>cpu-0.package_power1</c> are two package
/// power sensors on instance 0, while <c>cpu-1.package_power0</c> is instance 1. Never encode
/// the instance in the role.
/// </description></item>
/// </list>
/// <para>
/// The same hardware must always yield the same keys: keys are derived only from stable
/// hardware identities (device topology, labels, PCI/sysfs paths), never from timestamps,
/// enumeration side effects or locale.
/// </para>
/// <para>
/// <b>Calculated keys (ticket #84) — a second, deliberately disjoint grammar:</b>
/// <c>calculated.&lt;subsystem&gt;.&lt;name&gt;</c> — e.g. <c>calculated.system.overall</c>.
/// Calculated sensors (see <see cref="SensorKind.Calculated"/>) are derived readings, not
/// hardware instances: they carry no component-index, so they do NOT fit the
/// <c>&lt;component&gt;-&lt;index&gt;.&lt;role&gt;</c> scheme above (two dots, no component).
/// The grammar is FIXED IN CODE (<see cref="BuildCalculated"/> builds, <see cref="TryParseCalculated"/>
/// parses; malformed variants are rejected):
/// </para>
/// <list type="bullet">
/// <item><description>
/// <b>shape</b>: exactly three <c>.</c>-separated segments; the first is the literal
/// <c>calculated</c> (case-sensitive — keys are lowercase by convention, like the component
/// keys).
/// </description></item>
/// <item><description>
/// <b>subsystem / name</b>: non-empty slugs of <c>[a-z0-9]</c> — lowercase alphanumerics
/// ONLY. Deliberately NO <c>_</c> (unlike hardware roles): the HA discovery-topic sanitizer
/// maps <c>.</c> → <c>_</c>, and with two dots a calculated key's sanitized form must stay
/// uniquely factorable or two distinct keys could share one discovery topic level
/// (<c>calculated.a_b.c</c> vs <c>calculated.a.b_c</c> would both sanitize to
/// <c>calculated_a_b_c</c>). Underscore-free segments keep the sanitizer injective across
/// the WHOLE key space — see the collision-freedom argument in
/// <c>Cpt.HomeAssistant.HaDiscoveryConfigBuilder</c>.
/// </description></item>
/// </list>
/// <para>
/// <b>Disjointness from the hardware scheme (pinned by tests):</b> a hardware key always
/// matches <c>^[a-z]+-[0-9]+\.[a-z0-9_]+$</c> (a component key, a <c>-</c>, an index, ONE
/// dot) and no component group is named <c>calculated</c>; a calculated key always starts
/// with <c>calculated.</c> and carries exactly two dots. The two grammars can never produce
/// the same key — state topics (raw keys) and discovery topics (sanitized forms: hardware
/// levels always contain <c>-</c>, calculated levels never do) cannot collide.
/// </para>
/// <para>
/// <b>MQTT/HA safety:</b> keys are safe to embed directly in MQTT topics and Home Assistant
/// entity ids <b>as-is</b> — no mapping or sanitization function is needed for those.
/// <c>-</c> and <c>.</c> are valid within a single MQTT topic level (neither is a level
/// separator nor a wildcard, unlike <c>/</c>, <c>+</c> and <c>#</c>), so a key never injects
/// an extra topic level into <c>&lt;topic_prefix&gt;/&lt;host&gt;/&lt;sensor-key&gt;/state</c>
/// nor breaks subscription filters; keys are ASCII-only, so HA entity-id sanitization is
/// deterministic (HA slugifies entity ids; unique ids accept any characters). This holds
/// for calculated keys too — their segments are even stricter (<c>[a-z0-9]</c>).
/// <para>
/// <b>Exception — HA discovery topics:</b> Home Assistant's MQTT discovery topic matcher
/// only accepts <c>[a-zA-Z0-9_-]</c> in the host/key levels and SILENTLY ignores configs
/// on topics containing anything else, so the discovery layer sanitizes the key for the
/// DISCOVERY topic only (<c>.</c> → <c>_</c>, e.g. <c>cpu-0_package_power0</c>,
/// <c>calculated_system_overall</c> — see <c>Cpt.HomeAssistant.HaDiscoveryConfigBuilder</c>).
/// The state topic and the entity unique id keep the raw key.
/// </para>
/// </para>
/// </summary>
public static class SensorKeys
{
    /// <summary>Separator between component and instance index (e.g. <c>cpu-0</c>).</summary>
    public const string InstanceSeparator = "-";

    /// <summary>Separator between the instance part and the role (e.g. <c>...package_power0</c>).</summary>
    public const string RoleSeparator = ".";

    /// <summary>
    /// The fixed first segment of a calculated key (ticket #84): <c>calculated</c>. A
    /// calculated key is <c>calculated.&lt;subsystem&gt;.&lt;name&gt;</c> — the reserved
    /// prefix is what makes the calculated grammar disjoint from the hardware scheme (no
    /// component group is named <c>calculated</c>).
    /// </summary>
    public const string CalculatedPrefix = "calculated";

    /// <summary>
    /// Builds the normalized key <c>&lt;component&gt;-&lt;index&gt;.&lt;role&gt;</c>.
    /// </summary>
    /// <param name="component">Component group of the sensor.</param>
    /// <param name="index">0-based instance number of the component (must be &gt;= 0).</param>
    /// <param name="role">Raw role slug (normalized via <see cref="SanitizeRole"/>; e.g.
    /// <c>Package Power 0</c> becomes <c>package_power_0</c> after normalization — pass roles
    /// that already read like slugs where possible).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="index"/> is negative.</exception>
    /// <exception cref="ArgumentException"><paramref name="role"/> normalizes to an empty string.</exception>
    public static string Build(ComponentGroup component, int index, string role)
    {
        ArgumentNullException.ThrowIfNull(role);

        if (index < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, "Sensor key instance index must be >= 0.");
        }

        var normalizedRole = SanitizeRole(role);
        if (normalizedRole.Length == 0)
        {
            throw new ArgumentException("Sensor key role must not be empty after normalization.", nameof(role));
        }

        return string.Concat(
            component.ToKey(),
            InstanceSeparator,
            index.ToString(CultureInfo.InvariantCulture),
            RoleSeparator,
            normalizedRole);
    }

    /// <summary>
    /// Builds a calculated sensor key <c>calculated.&lt;subsystem&gt;.&lt;name&gt;</c>
    /// (ticket #84 — e.g. <c>calculated.system.overall</c>). STRICT by design: calculated
    /// names are code-fixed slugs (not dirty hardware labels), so the segments are validated
    /// as given — non-empty, <c>[a-z0-9]</c> only (no <c>_</c>, no case folding, no
    /// sanitizing; see the class remarks for why underscores are excluded). A producer that
    /// passes anything else has a bug, not a label to normalize.
    /// </summary>
    /// <param name="subsystem">The calculated subsystem segment (e.g. <c>system</c>).</param>
    /// <param name="name">The calculated sensor name segment (e.g. <c>overall</c>).</param>
    /// <exception cref="ArgumentNullException"><paramref name="subsystem"/> or <paramref name="name"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A segment is empty or contains a character outside
    /// <c>[a-z0-9]</c>.</exception>
    public static string BuildCalculated(string subsystem, string name)
    {
        ArgumentNullException.ThrowIfNull(subsystem);
        ArgumentNullException.ThrowIfNull(name);

        ValidateCalculatedSegment(subsystem, nameof(subsystem));
        ValidateCalculatedSegment(name, nameof(name));

        return string.Concat(
            CalculatedPrefix,
            RoleSeparator,
            subsystem,
            RoleSeparator,
            name);
    }

    /// <summary>
    /// Parses a calculated sensor key (ticket #84): accepts exactly the
    /// <c>calculated.&lt;subsystem&gt;.&lt;name&gt;</c> shape that <see cref="BuildCalculated"/>
    /// emits — three <c>.</c>-separated segments, the first the literal <c>calculated</c>
    /// (case-sensitive), the other two non-empty <c>[a-z0-9]</c> slugs. Everything else is
    /// malformed and rejected (wrong segment count, wrong case, <c>_</c>/<c>-</c>/topic-unsafe
    /// characters, hardware-scheme keys).
    /// </summary>
    /// <param name="key">The candidate key (e.g. <c>calculated.system.overall</c>).</param>
    /// <param name="subsystem">The parsed subsystem segment on success; <see langword="null"/> on failure.</param>
    /// <param name="name">The parsed name segment on success; <see langword="null"/> on failure.</param>
    /// <returns><see langword="true"/> if <paramref name="key"/> is a valid calculated key.</returns>
    public static bool TryParseCalculated(string? key, out string? subsystem, out string? name)
    {
        subsystem = null;
        name = null;

        if (key is null)
        {
            return false;
        }

        var segments = key.Split(RoleSeparator);
        if (segments.Length != 3 || !string.Equals(segments[0], CalculatedPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (!IsValidCalculatedSegment(segments[1]) || !IsValidCalculatedSegment(segments[2]))
        {
            return false;
        }

        subsystem = segments[1];
        name = segments[2];
        return true;
    }

    /// <summary>
    /// The calculated segment character class: non-empty, <c>[a-z0-9]</c> (lowercase
    /// alphanumerics — deliberately no <c>_</c>; see the class remarks). Shared by
    /// <see cref="BuildCalculated"/> and <see cref="TryParseCalculated"/> so the build and
    /// parse acceptance rules can never drift.
    /// </summary>
    private static bool IsValidCalculatedSegment(string segment)
    {
        if (segment.Length == 0)
        {
            return false;
        }

        foreach (var c in segment)
        {
            if (!(c is >= 'a' and <= 'z' or >= '0' and <= '9'))
            {
                return false;
            }
        }

        return true;
    }

    private static void ValidateCalculatedSegment(string segment, string paramName)
    {
        if (!IsValidCalculatedSegment(segment))
        {
            throw new ArgumentException(
                $"Calculated sensor key '{paramName}' must be a non-empty lowercase [a-z0-9] slug " +
                $"(got '{segment}') — the calculated grammar (calculated.<subsystem>.<name>) admits no " +
                "underscores, dashes, dots or case variants; see SensorKeys.");
        }
    }

    /// <summary>
    /// Normalizes a raw role into a key-safe slug: lowercase, <c>[a-z0-9]</c> kept, runs of
    /// any other character collapsed to a single <c>_</c>, leading/trailing <c>_</c> trimmed.
    /// The result is always ASCII, so the resulting key is safe in MQTT topics and HA entity
    /// ids (not in HA discovery topics — the discovery layer sanitizes those; see the class
    /// remarks).
    /// </summary>
    /// <example>
    /// <c>"Package Power"</c> → <c>"package_power"</c><br/>
    /// <c>"+12V Rail"</c> → <c>"12v_rail"</c><br/>
    /// <c>"CPU-Core"</c> → <c>"cpu_core"</c>
    /// </example>
    public static string SanitizeRole(string role)
    {
        ArgumentNullException.ThrowIfNull(role);

        var builder = new StringBuilder(role.Length);
        var pendingSeparator = false;

        foreach (var c in role.Trim())
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                if (pendingSeparator && builder.Length > 0)
                {
                    builder.Append('_');
                }

                pendingSeparator = false;
                builder.Append(char.ToLowerInvariant(c));
            }
            else
            {
                pendingSeparator = true;
            }
        }

        return builder.ToString();
    }
}
