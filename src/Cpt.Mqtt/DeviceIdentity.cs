using System.Net;
using Cpt.Core.Configuration;

namespace Cpt.Mqtt;

/// <summary>
/// The device-identity seam shared by the MQTT publisher and the Home Assistant discovery
/// layer (ticket #5): the topic <c>&lt;host&gt;</c> segment, the derived default client id
/// and the Home Assistant device identifier all derive from ONE value —
/// <c>mqtt.device_name</c> when set, else the machine hostname. Keeping the derivation in
/// a single place guarantees that the topics, the broker session and the HA device of one
/// machine stay tied together — and that tests can pin the machine hostname once
/// (see the <c>HostName</c> tuning seam of <c>MqttPublisher</c> and the
/// <c>machineHostName</c> seam of <c>HaDiscoveryPublisher</c>).
/// </summary>
public static class DeviceIdentity
{
    /// <summary>
    /// Base name of the derived default client id AND of the Home Assistant device
    /// identifier: <c>&lt;BaseName&gt;-&lt;sanitized device identity&gt;</c> (e.g.
    /// <c>computer-power-tracker-work_laptop</c>). Two machines sharing one broker must
    /// never collide on the derived client id (session takeover) nor on the HA device id.
    /// </summary>
    public const string BaseName = "computer-power-tracker";

    /// <summary>
    /// The raw device identity: <paramref name="options"/>'s <c>mqtt.device_name</c> when
    /// set, else <paramref name="machineHostName"/> (the machine hostname in production —
    /// <see cref="Dns.GetHostName"/>; tests pin it to stay deterministic).
    /// <para>
    /// An empty/whitespace hostname must NOT fail startup: when no <c>device_name</c> is
    /// set, the empty value flows into <see cref="MqttTopicLayout.SanitizeHostSegment"/>,
    /// which degrades to its <c>"unknown"</c> fallback segment (the pre-ticket-#5
    /// behavior — review finding M2). <c>null</c> is a programming error at this seam
    /// (<see cref="Dns.GetHostName"/> never returns null); the empty-value degradation is
    /// an environment condition, not one.
    /// </para>
    /// </summary>
    public static string ResolveHostName(MqttOptions options, string machineHostName)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(machineHostName);

        return string.IsNullOrWhiteSpace(options.DeviceName) ? machineHostName : options.DeviceName;
    }

    /// <summary>
    /// The sanitized, MQTT-topic-safe host segment behind the topic <c>&lt;host&gt;</c>
    /// level (see <see cref="MqttTopicLayout.SanitizeHostSegment"/>).
    /// </summary>
    public static string ResolveHostSegment(MqttOptions options, string machineHostName) =>
        MqttTopicLayout.SanitizeHostSegment(ResolveHostName(options, machineHostName));

    /// <summary>
    /// The per-device id shared by the derived default client id (used when
    /// <c>mqtt.client_id</c> is empty) and the Home Assistant device identifier:
    /// <c>&lt;BaseName&gt;-&lt;host segment&gt;</c>.
    /// </summary>
    public static string ResolveDeviceId(MqttOptions options, string machineHostName) =>
        BaseName + "-" + ResolveHostSegment(options, machineHostName);
}