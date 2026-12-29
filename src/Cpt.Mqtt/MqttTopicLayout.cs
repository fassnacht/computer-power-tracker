using System.Text;

namespace Cpt.Mqtt;

/// <summary>
/// MQTT topic layout for ticket #4:
/// <list type="bullet">
/// <item><description>Sensor states: <c>&lt;topic_prefix&gt;/&lt;host&gt;/&lt;sensor-key&gt;/state</c></description></item>
/// <item><description>Availability: <c>&lt;topic_prefix&gt;/&lt;host&gt;/availability</c> (LWT <c>offline</c>,
/// published <c>online</c> on every connect/reconnect)</description></item>
/// </list>
/// The host segment is the sanitized machine hostname (MQTT-topic-safe, lowercase); sensor
/// keys are already topic-safe as-is (see the <c>SensorKeys</c> docs in Cpt.Core — <c>.</c> and
/// <c>-</c> are valid inside a topic level, only <c>/</c>, <c>+</c> and <c>#</c> are separators/
/// wildcards). Kept as pure static functions so the layout is unit-testable without a broker.
/// <para>
/// <b>Calculated keys (ticket #84) use the SAME layout</b> — <c>&lt;prefix&gt;/&lt;host&gt;/calculated.&lt;subsystem&gt;.&lt;name&gt;/state</c>,
/// e.g. <c>cpt/testhost/calculated.system.overall/state</c>. No separate scheme exists or is
/// needed: the two key grammars are disjoint by construction (a hardware key always matches
/// <c>^[a-z]+-[0-9]+\.[a-z0-9_]+$</c> with no component group named <c>calculated</c>; a
/// calculated key always starts with <c>calculated.</c> and carries two dots), so a calculated
/// state topic can never collide with a hardware one — and the extra dot is still just a
/// character inside ONE topic level (no wildcard/level-separator risk: calculated segments
/// are <c>[a-z0-9]</c>). The disjointness is pinned by tests (SensorKeysTests /
/// MqttTopicLayoutTests), not incidental.
/// </para>
/// </summary>
public static class MqttTopicLayout
{
    /// <summary>Availability payload announced on connect (and every successful reconnect).</summary>
    public const string OnlinePayload = "online";

    /// <summary>
    /// Availability payload of the last will and testament — published by the broker on an
    /// unexpected disconnect — and of the explicit announcement on graceful shutdown.
    /// </summary>
    public const string OfflinePayload = "offline";

    /// <summary>Final topic segment of the availability topic.</summary>
    public const string AvailabilitySuffix = "availability";

    /// <summary>Final topic segment of sensor state topics.</summary>
    public const string StateSuffix = "state";

    /// <summary>
    /// Fallback topic prefix when <c>mqtt.topic_prefix</c> is empty/whitespace. The config
    /// schema does not validate the prefix as non-empty (unlike <c>mqtt.host</c>), so an
    /// empty value would otherwise produce a topic with an empty first level.
    /// </summary>
    public const string FallbackTopicPrefix = "cpt";

    /// <summary>Host segment used when the machine hostname sanitizes to nothing.</summary>
    public const string FallbackHostSegment = "unknown";

    /// <summary>Trims the configured prefix; falls back to <see cref="FallbackTopicPrefix"/> when empty.</summary>
    public static string NormalizeTopicPrefix(string? topicPrefix) =>
        string.IsNullOrWhiteSpace(topicPrefix) ? FallbackTopicPrefix : topicPrefix.Trim();

    /// <summary>
    /// Sanitizes a machine hostname into an MQTT-topic-safe segment: trimmed, lowercased
    /// (invariant), <c>[a-z0-9._-]</c> kept, every run of any other character (including
    /// <c>/</c>, <c>+</c>, <c>#</c>, whitespace and control characters) collapsed to a single
    /// <c>_</c>, leading/trailing <c>_</c> avoided; empty result → <see cref="FallbackHostSegment"/>.
    /// </summary>
    /// <example>
    /// <c>"My Laptop"</c> → <c>"my_laptop"</c><br/>
    /// <c>"DEV-PC"</c> → <c>"dev-pc"</c><br/>
    /// <c>"host/name"</c> → <c>"host_name"</c>
    /// </example>
    public static string SanitizeHostSegment(string? hostname)
    {
        if (string.IsNullOrWhiteSpace(hostname))
        {
            return FallbackHostSegment;
        }

        var builder = new StringBuilder(hostname.Length);
        var pendingSeparator = false;

        foreach (var c in hostname.Trim().ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-' or '_')
            {
                if (pendingSeparator && builder.Length > 0)
                {
                    builder.Append('_');
                }

                pendingSeparator = false;
                builder.Append(c);
            }
            else
            {
                pendingSeparator = true;
            }
        }

        // A trailing pending separator is simply never appended (leading ones are blocked by
        // the builder.Length > 0 guard above), so the result never starts/ends with '_'.
        return builder.Length == 0 ? FallbackHostSegment : builder.ToString();
    }

    /// <summary>Builds the sensor state topic <c>&lt;prefix&gt;/&lt;host&gt;/&lt;sensor-key&gt;/state</c>.</summary>
    public static string StateTopic(string topicPrefix, string hostSegment, string sensorKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sensorKey);

        return string.Join(
            '/',
            NormalizeTopicPrefix(topicPrefix),
            hostSegment,
            sensorKey,
            StateSuffix);
    }

    /// <summary>Builds the availability topic <c>&lt;prefix&gt;/&lt;host&gt;/availability</c>.</summary>
    public static string AvailabilityTopic(string topicPrefix, string hostSegment) =>
        string.Join('/', NormalizeTopicPrefix(topicPrefix), hostSegment, AvailabilitySuffix);
}
