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
/// <b>MQTT/HA safety:</b> keys are safe to embed directly in MQTT topics and Home Assistant
/// entity ids <b>as-is</b> — no mapping or sanitization function is needed for those.
/// <c>-</c> and <c>.</c> are valid within a single MQTT topic level (neither is a level
/// separator nor a wildcard, unlike <c>/</c>, <c>+</c> and <c>#</c>), so a key never injects
/// an extra topic level into <c>&lt;topic_prefix&gt;/&lt;host&gt;/&lt;sensor-key&gt;/state</c>
/// nor breaks subscription filters; keys are ASCII-only, so HA entity-id sanitization is
/// deterministic (HA slugifies entity ids; unique ids accept any characters).
/// <para>
/// <b>Exception — HA discovery topics:</b> Home Assistant's MQTT discovery topic matcher
/// only accepts <c>[a-zA-Z0-9_-]</c> in the host/key levels and SILENTLY ignores configs
/// on topics containing anything else, so the discovery layer sanitizes the key for the
/// DISCOVERY topic only (<c>.</c> → <c>_</c>, e.g. <c>cpu-0_package_power0</c> — see
/// <c>Cpt.HomeAssistant.HaDiscoveryConfigBuilder</c>). The state topic and the entity
/// unique id keep the raw key.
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
