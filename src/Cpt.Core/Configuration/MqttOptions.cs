using System.ComponentModel.DataAnnotations;

namespace Cpt.Core.Configuration;

/// <summary>
/// MQTT broker connection and publication settings (YAML section <c>mqtt</c>).
/// </summary>
public sealed class MqttOptions
{
    /// <summary>Broker hostname or address; must not be empty.</summary>
    [NonEmptyString(ErrorMessage = "mqtt.host must not be empty.")]
    public string Host { get; set; } = "localhost";

    /// <summary>Broker TCP port (1-65535).</summary>
    [Range(1, 65535, ErrorMessage = "mqtt.port must be between 1 and 65535.")]
    public int Port { get; set; } = 1883;

    /// <summary>Username for broker authentication (empty = no authentication).</summary>
    public string User { get; set; } = "";

    /// <summary>Password for broker authentication (empty = no authentication).</summary>
    public string Password { get; set; } = "";

    /// <summary>Whether to connect via TLS.</summary>
    public bool Tls { get; set; }

    /// <summary>MQTT client id; must not be empty when set.</summary>
    [NonEmptyString(ErrorMessage = "mqtt.client_id must not be empty.")]
    public string ClientId { get; set; } = "computer-power-tracker";

    /// <summary>Prefix for sensor state topics: &lt;topic_prefix&gt;/&lt;host&gt;/&lt;sensor-key&gt;/state.</summary>
    public string TopicPrefix { get; set; } = "cpt";

    /// <summary>Prefix for Home Assistant MQTT discovery topics.</summary>
    public string DiscoveryPrefix { get; set; } = "homeassistant";

    /// <summary>QoS level for retained sensor state messages (0, 1 or 2).</summary>
    [Range(0, 2, ErrorMessage = "mqtt.qos must be 0, 1 or 2.")]
    public int Qos { get; set; } = 1;

    /// <summary>Whether sensor state messages are retained.</summary>
    public bool Retain { get; set; } = true;
}
