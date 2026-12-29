using System.Text.Json;
using System.Text.Json.Serialization;
using Cpt.Core.Sensors;
using Cpt.Mqtt;

namespace Cpt.HomeAssistant;

/// <summary>
/// Builds the Home Assistant MQTT discovery config payload for one sensor (ticket #5),
/// following the official MQTT discovery specification
/// (https://www.home-assistant.io/integrations/mqtt/#mqtt-discovery). Pure/static by
/// design: the resolved sensor inputs (<see cref="HaDiscoverySensor"/>) and the
/// device/layout context (<see cref="HaDiscoveryContext"/>) arrive as explicit arguments
/// — the builder never reads config and has no MQTT client dependency (the topic
/// construction reuses the shared <see cref="MqttTopicLayout"/> so the advertised
/// state/availability topics can never drift from the real ones). That makes the whole
/// payload contract golden-testable without a broker.
/// <para>
/// <b>Resolved inputs (ticket #6):</b> <see cref="HaDiscoverySensor.TopicKey"/> and
/// <see cref="HaDiscoverySensor.Name"/> carry the RESOLVED values — the filter pipeline
/// (<c>collector.sensor_filters.overrides</c>: <c>topic_key</c>, <c>name</c>) folds its
/// overrides into the sensors BEFORE <see cref="HaDiscoveryPublisher"/> derives these
/// inputs, so the builder only ever sees resolved, validated values.
/// </para>
/// </summary>
public static class HaDiscoveryConfigBuilder
{
    /// <summary>
    /// Home Assistant's default discovery prefix (the README topic layout uses it). Used
    /// when <c>mqtt.discovery_prefix</c> is empty/whitespace (the config key exists and
    /// defaults to this value — see <see cref="Cpt.Core.Configuration.MqttOptions"/>).
    /// </summary>
    public const string DefaultDiscoveryPrefix = "homeassistant";

    /// <summary>Final topic segment of discovery config topics.</summary>
    public const string ConfigSuffix = "config";

    /// <summary>Discovery platform segment for sensors.</summary>
    public const string SensorPlatformSegment = "sensor";

    /// <summary>
    /// Fixed unique-id prefix — ticket #5: <c>cpt_&lt;host&gt;_&lt;sensor-key&gt;</c>.
    /// Deliberately NOT derived from <c>mqtt.topic_prefix</c>: unique ids are stable
    /// entity identities in Home Assistant, so changing the state-topic prefix must not
    /// recreate the HA entities (a changed unique_id orphans the old entity registry
    /// entry). The host segment DOES participate — it is the per-machine identity.
    /// </summary>
    public const string UniqueIdPrefix = "cpt";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        // Explicit [JsonPropertyName] attributes carry the snake_case HA keys; null
        // properties are omitted (device_class for sensors without a matching HA device
        // class, origin.support_url when no repository URL is embedded).
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Trims the configured discovery prefix; falls back to <see cref="DefaultDiscoveryPrefix"/> when empty.</summary>
    public static string NormalizeDiscoveryPrefix(string? discoveryPrefix) =>
        string.IsNullOrWhiteSpace(discoveryPrefix) ? DefaultDiscoveryPrefix : discoveryPrefix.Trim();

    /// <summary>
    /// Builds the discovery config topic
    /// <c>&lt;discovery_prefix&gt;/sensor/&lt;host&gt;/&lt;sensor-key&gt;/config</c> (the
    /// layout already designed in the README's MQTT topic table), with BOTH the host
    /// (node_id) and the sensor-key (object_id) levels sanitized to HA's discovery-topic
    /// character class — see <see cref="SanitizeDiscoverySegment"/>. The state topic and
    /// unique_id keep the RAW key: HA subscribes to the exact state-topic string carried
    /// in the payload, and unique ids accept any characters.
    /// </summary>
    public static string DiscoveryTopic(string discoveryPrefix, string hostSegment, string topicKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostSegment);
        ArgumentException.ThrowIfNullOrWhiteSpace(topicKey);

        return string.Join(
            '/',
            NormalizeDiscoveryPrefix(discoveryPrefix),
            SensorPlatformSegment,
            SanitizeDiscoverySegment(hostSegment),
            SanitizeDiscoverySegment(topicKey),
            ConfigSuffix);
    }

    /// <summary>
    /// Sanitizes one discovery-topic level to the character class HA's discovery topic
    /// matcher accepts — <c>[a-zA-Z0-9_-]</c> (HA core <c>mqtt/discovery.py</c>,
    /// <c>TOPIC_MATCHER</c>): every character outside the class becomes <c>_</c>.
    /// <para>
    /// On the real grammar this is effectively a <c>.</c>→<c>_</c> replacement and therefore
    /// COLLISION-FREE across the whole key space (pinned by tests):
    /// <list type="bullet">
    /// <item><description><b>Hardware keys</b> (<c>&lt;component&gt;-&lt;index&gt;.&lt;role&gt;</c>,
    /// role slugs <c>[a-z0-9_]</c>) carry exactly ONE <c>.</c>; component keys contain no
    /// <c>_</c>, so the sanitized form re-splits uniquely at the first <c>_</c> after the
    /// <c>&lt;component&gt;-&lt;index&gt;</c> prefix — two distinct hardware keys never map
    /// to the same sanitized form.</description></item>
    /// <item><description><b>Calculated keys</b> (ticket #84: <c>calculated.&lt;subsystem&gt;.&lt;name&gt;</c>)
    /// carry TWO dots — and their segments are <c>[a-z0-9]</c>, deliberately WITHOUT <c>_</c>
    /// (see <see cref="SensorKeys"/>): with underscore-free segments the sanitized form
    /// <c>calculated_&lt;subsystem&gt;_&lt;name&gt;</c> re-splits uniquely at the first <c>_</c>
    /// after the prefix, so no ambiguous pair like <c>calculated.a_b.c</c> vs
    /// <c>calculated.a.b_c</c> (both → <c>calculated_a_b_c</c>) can exist.</description></item>
    /// <item><description><b>Cross-grammar</b>: a sanitized hardware level ALWAYS contains
    /// <c>-</c> (the component-index separator); a sanitized calculated level NEVER does
    /// (prefix + <c>[a-z0-9]</c> segments) — the two families are disjoint.</description></item>
    /// </list>
    /// For the host level the input is already MQTT-topic-sanitized
    /// (<see cref="MqttTopicLayout.SanitizeHostSegment"/>: <c>[a-z0-9._-]</c>) — only a
    /// pathological hostname pair differing SOLELY in <c>.</c> vs <c>_</c> would share a
    /// node_id; that edge is accepted, because the alternative (dotted topics) breaks
    /// discovery for EVERY dotted hostname — HA silently drops those configs.
    /// </para>
    /// <para>
    /// The full-class normalization (not just <c>.</c>) is deliberate: HA SILENTLY drops
    /// discovery configs whose topic fails the matcher (logged as "illegal discovery
    /// topic", no entity created), so over-sanitizing can never cost entities while
    /// under-sanitizing silently breaks discovery.
    /// </para>
    /// </summary>
    private static string SanitizeDiscoverySegment(string segment)
    {
        var sanitized = new char[segment.Length];
        for (var i = 0; i < segment.Length; i++)
        {
            var c = segment[i];
            sanitized[i] = c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-' ? c : '_';
        }

        return new string(sanitized);
    }

    /// <summary>
    /// Builds the discovery config JSON payload for <paramref name="sensor"/> in the
    /// <paramref name="context"/>. All fields follow the HA MQTT discovery specification
    /// for the sensor platform, PLUS the one CPT extension attribute <c>kind</c> (ticket
    /// #88 — see its remarks); see <see cref="MapDeviceClass"/> for the deliberate
    /// per-<see cref="SensorType"/> mapping decisions.
    /// </summary>
    public static string Build(HaDiscoverySensor sensor, HaDiscoveryContext context)
    {
        ArgumentNullException.ThrowIfNull(sensor);
        ArgumentNullException.ThrowIfNull(context);

        // Fail fast on blank resolved inputs: an empty display name would create a
        // nameless HA entity; an empty topic key would build an empty state-topic level
        // (and an empty discovery-topic level). HA's failure mode on a broken config is
        // silent, so a broken config must never reach the broker.
        ArgumentException.ThrowIfNullOrWhiteSpace(sensor.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(sensor.TopicKey);

        return JsonSerializer.Serialize(
            new PayloadModel(
                sensor.Name,
                UniqueIdPrefix + "_" + context.HostSegment + "_" + sensor.TopicKey,
                MqttTopicLayout.StateTopic(context.TopicPrefix, context.HostSegment, sensor.TopicKey),
                ValueTemplate,
                sensor.Type.GetUnit(),
                MapDeviceClass(sensor.Type),
                StateClassMeasurement,
                sensor.Kind.ToString().ToLowerInvariant(),
                MqttTopicLayout.AvailabilityTopic(context.TopicPrefix, context.HostSegment),
                context.ExpireAfterSeconds,
                new OriginModel(context.OriginName, context.SwVersion, context.OriginSupportUrl),
                new DeviceModel(
                    [context.DeviceIdentifier],
                    context.DeviceName,
                    context.Manufacturer,
                    context.Model,
                    context.SwVersion)),
            SerializerOptions);
    }

    /// <summary>
    /// The state payload of every sensor is the JSON object built by
    /// <c>Cpt.Mqtt.SensorStatePayload</c> (<c>{"value": ..., "unit": ..., ...}</c>) —
    /// without this template HA would treat the whole JSON document as the entity state
    /// (not a number, no statistics, device-class rendering broken). The template
    /// extracts the numeric reading.
    /// </summary>
    private const string ValueTemplate = "{{ value_json.value }}";

    /// <summary>
    /// Every mapped sensor type is an instantaneous reading — HA's <c>measurement</c>
    /// state class (long-term statistics). An energy-like type would be
    /// <c>total_increasing</c>, but <see cref="SensorType"/> has no such value today
    /// (ticket #5 mapping table); if Phase 5's power estimation adds one, map it to the
    /// HA <c>energy</c> device class + <c>total_increasing</c> state class here.
    /// </summary>
    private const string StateClassMeasurement = "measurement";

    /// <summary>
    /// <see cref="SensorType"/> → HA sensor device_class mapping, verified against the
    /// HA sensor device-class list (a WRONG device_class is worse than none — HA picks
    /// icons/units/behavior from it and rejects mismatched units). Ticket #45 (power-only
    /// cut): Power is the only remaining sensor type, so <c>power</c> is the only mapping;
    /// the pre-cut temperature/voltage/fan mappings are gone with the collection cut.
    /// The defensive <c>_ => null</c> stays: any future <see cref="SensorType"/> without
    /// a deliberate mapping here stays a generic sensor rather than guessing a class.
    /// Ticket #88: the KIND is NOT part of this mapping — device_class stays the
    /// physical-quantity class (<c>power</c>) for every kind; the origin rides the
    /// separate <c>kind</c> attribute (see <see cref="PayloadModel.Kind"/>).
    /// </summary>
    private static string? MapDeviceClass(SensorType type) => type switch
    {
        SensorType.Power => "power",
        _ => null, // defensive: unknown future types publish as generic sensors
    };

    private sealed record PayloadModel(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("unique_id")] string UniqueId,
        [property: JsonPropertyName("state_topic")] string StateTopic,
        [property: JsonPropertyName("value_template")] string ValueTemplate,
        [property: JsonPropertyName("unit_of_measurement")] string UnitOfMeasurement,
        [property: JsonPropertyName("device_class")] string? DeviceClass,
        [property: JsonPropertyName("state_class")] string StateClass,
        // Ticket #88: the `kind` attribute — the sensor's ORIGIN
        // (hardware/calculated/estimated, lower-cased), a CPT-SPECIFIC extension of the
        // discovery payload (NOT an HA-spec key): HA's documented posture is that
        // unknown discovery-payload keys are "allowed but ignored"
        // (https://www.home-assistant.io/integrations/mqtt/), so it is safe across HA
        // versions and changes no entity behavior — it exists so the origin taxonomy is
        // visible to anyone inspecting a config (HA debug info, an MQTT client).
        // Deliberately NOT entity naming (name churn on every dashboard) and NOT a
        // device attribute (kind is per-sensor; the device block is per-machine).
        // Position: with the classification metadata (after state_class).
        [property: JsonPropertyName("kind")] string Kind,
        [property: JsonPropertyName("availability_topic")] string AvailabilityTopic,
        [property: JsonPropertyName("expire_after")] int ExpireAfter,
        [property: JsonPropertyName("origin")] OriginModel Origin,
        [property: JsonPropertyName("device")] DeviceModel Device);

    private sealed record OriginModel(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("sw_version")] string SwVersion,
        [property: JsonPropertyName("support_url")] string? SupportUrl);

    private sealed record DeviceModel(
        [property: JsonPropertyName("identifiers")] string[] Identifiers,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("manufacturer")] string Manufacturer,
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("sw_version")] string SwVersion);
}

/// <summary>
/// One sensor's RESOLVED discovery inputs (ticket #5). <see cref="TopicKey"/> and
/// <see cref="Name"/> are explicit resolved values — <see cref="HaDiscoveryPublisher"/>
/// derives them from the sensor (<c>HardwareSensor.Key</c> / <c>HardwareSensor.Name</c>),
/// and the filter pipeline (ticket #6) folds its resolved overrides (<c>topic_key</c>,
/// <c>name</c>) into those sensors before they arrive. The builder itself never
/// resolves anything from config.
/// </summary>
public sealed record HaDiscoverySensor
{
    /// <summary>
    /// The resolved MQTT topic key — one topic level (e.g. <c>cpu-0.package_power0</c>);
    /// drives the state topic, the discovery topic and the unique id.
    /// </summary>
    public required string TopicKey { get; init; }

    /// <summary>The resolved entity display name (e.g. "CPU Package Power").</summary>
    public required string Name { get; init; }

    /// <summary>The sensor's physical quantity — drives unit/device_class/state_class.</summary>
    public required SensorType Type { get; init; }

    /// <summary>
    /// The sensor's ORIGIN (ticket #84/#88) — drives the discovery payload's CPT-specific
    /// <c>kind</c> attribute (hardware/calculated/estimated — see the builder's remarks on
    /// that attribute). Required: a construction site that forgets the origin must not
    /// compile (the default would silently claim "hardware").
    /// </summary>
    public required SensorKind Kind { get; init; }
}

/// <summary>
/// Device + layout context for discovery configs (ticket #5), resolved ONCE by
/// <see cref="HaDiscoveryPublisher"/> from the config and the device-identity seam
/// (<see cref="DeviceIdentity"/> — the SAME seam as the MQTT client-id derivation), so
/// every config of one machine shares exactly one HA device.
/// </summary>
public sealed record HaDiscoveryContext
{
    /// <summary>The sanitized host segment (the topic <c>&lt;host&gt;</c> level).</summary>
    public required string HostSegment { get; init; }

    /// <summary>Stable HA device identifier (<see cref="DeviceIdentity.ResolveDeviceId"/>).</summary>
    public required string DeviceIdentifier { get; init; }

    /// <summary>Human-readable device name (mqtt.device_name when set, else the hostname).</summary>
    public required string DeviceName { get; init; }

    /// <summary>Device manufacturer (the project — see <see cref="HaDiscoveryPublisher"/>).</summary>
    public required string Manufacturer { get; init; }

    /// <summary>Device model (OS family + CPU architecture, e.g. "Linux X64").</summary>
    public required string Model { get; init; }

    /// <summary>Application software version (assembly informational version).</summary>
    public required string SwVersion { get; init; }

    /// <summary>Origin application name (HA discovery <c>origin</c> block).</summary>
    public required string OriginName { get; init; }

    /// <summary>Origin support URL (embedded repository URL); omitted when unavailable.</summary>
    public string? OriginSupportUrl { get; init; }

    /// <summary>The normalized <c>mqtt.topic_prefix</c> (state/availability topics).</summary>
    public required string TopicPrefix { get; init; }

    /// <summary>
    /// <c>expire_after</c> in seconds — HA marks the entity unavailable after this long
    /// without a state update (see <see cref="HaDiscoveryPublisher"/> for the derivation
    /// from the sampling interval).
    /// </summary>
    public required int ExpireAfterSeconds { get; init; }
}