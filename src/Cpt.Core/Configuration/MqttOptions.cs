using System.ComponentModel.DataAnnotations;

namespace Cpt.Core.Configuration;

/// <summary>
/// MQTT broker connection and publication settings (YAML section <c>mqtt</c>).
/// <para>
/// <b>Enablement (ticket #33):</b> publishing is controlled by <see cref="Enabled"/>
/// (default <c>true</c>, so configs without the key keep publishing exactly as before).
/// <c>enabled: false</c> is the off switch — the MQTT layer then registers a no-op
/// publisher and never contacts a broker. <see cref="Host"/> is validated non-empty
/// regardless of <see cref="Enabled"/> (an empty host is a typo in every mode; disable
/// publishing with <c>enabled: false</c>, not by clearing the host).
/// </para>
/// </summary>
public sealed class MqttOptions
{
    /// <summary>
    /// Master switch for MQTT publishing (default <c>true</c> — a config without this key
    /// behaves exactly as before ticket #33). <c>false</c> disables publishing entirely:
    /// no broker connection attempts, no TLS/CA validation, no credential handling.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Broker hostname or address; must not be empty (validated even when
    /// <see cref="Enabled"/> is <c>false</c> — use <c>enabled: false</c> to disable
    /// publishing, not an empty host).
    /// </summary>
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

    /// <summary>
    /// CA certificate for TLS broker validation (ticket #33): path to a PEM file
    /// (<c>-----BEGIN CERTIFICATE-----</c>) containing the CA certificate that signed the
    /// broker's certificate — e.g. a self-signed or private-CA broker. Empty (default) =
    /// OS-default certificate validation (unchanged behavior). Requires <see cref="Tls"/>:
    /// setting it without <c>tls: true</c> is a startup error, and a missing/unreadable/
    /// invalid file aborts startup too (fail fast — a silently ignored CA setting is a
    /// footgun of its own). Relative paths resolve against the process working directory;
    /// prefer absolute paths. If the file holds multiple PEM certificates, the first one
    /// is used.
    /// </summary>
    public string CaCertificate { get; set; } = "";

    /// <summary>
    /// MQTT client id. Empty (default) = derive a per-machine id from the device identity
    /// (<see cref="DeviceName"/> when set, else the machine hostname):
    /// <c>computer-power-tracker-&lt;sanitized device identity&gt;</c> (ticket #33 — two
    /// machines sharing one broker would otherwise take over each other's sessions with
    /// the same static default id). Set an explicit id only when a fixed id is required
    /// (e.g. broker ACLs); an explicitly set value is used verbatim (trimmed).
    /// </summary>
    public string ClientId { get; set; } = "";

    /// <summary>
    /// Friendly name for THIS device (ticket #33): when set, it replaces the machine
    /// hostname as the topic host segment (<c>&lt;topic_prefix&gt;/&lt;device&gt;/…</c>)
    /// and in the derived default <see cref="ClientId"/> — e.g. "work-laptop" instead of
    /// "DESKTOP-ABC123". The value is sanitized like a hostname (MQTT-topic-safe,
    /// lowercase — see <c>MqttTopicLayout.SanitizeHostSegment</c>). Empty (default) =
    /// fall back to the machine hostname (the pre-#33 behavior). Not to be confused with
    /// <see cref="Host"/>, which is the BROKER address.
    /// </summary>
    public string DeviceName { get; set; } = "";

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
