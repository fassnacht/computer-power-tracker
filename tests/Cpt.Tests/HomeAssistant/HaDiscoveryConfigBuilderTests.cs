using System.Text.Json;
using Cpt.Core.Sensors;
using Cpt.HomeAssistant;

namespace Cpt.Tests.HomeAssistant;

/// <summary>
/// Discovery payload builder (ticket #5): golden tests against the HA MQTT discovery
/// specification (https://www.home-assistant.io/integrations/mqtt/#mqtt-discovery) —
/// exact JSON shape, every required field, the full SensorType → unit/device_class/
/// state_class mapping table and the device block. The builder is pure (explicit inputs,
/// no config/MQTT), so the whole contract is asserted without a broker.
/// </summary>
public class HaDiscoveryConfigBuilderTests
{
    private const string SupportUrl = "https://github.com/fassnacht/computer-power-tracker";

    private static readonly HaDiscoveryContext GoldenContext = new()
    {
        HostSegment = "testhost",
        DeviceIdentifier = "computer-power-tracker-testhost",
        DeviceName = "TestHost",
        Manufacturer = "computer-power-tracker",
        Model = "Linux X64",
        SwVersion = "1.2.3",
        OriginName = "computer-power-tracker",
        OriginSupportUrl = SupportUrl,
        TopicPrefix = "cpt",
        ExpireAfterSeconds = 30,
    };

    private static HaDiscoverySensor Sensor(string topicKey, string name, SensorType type) => new()
    {
        TopicKey = topicKey,
        Name = name,
        Type = type,
    };

    [Fact]
    public void Build_PowerSensor_MatchesGoldenPayload()
    {
        // Golden contract: exact JSON (field order = model declaration order), snake_case
        // HA keys, camelCase-free. device_class present for power.
        var payload = HaDiscoveryConfigBuilder.Build(
            Sensor("cpu-0.package_power0", "CPU Package Power", SensorType.Power),
            GoldenContext);

        Assert.Equal(
            """
            {"name":"CPU Package Power","unique_id":"cpt_testhost_cpu-0.package_power0","state_topic":"cpt/testhost/cpu-0.package_power0/state","value_template":"{{ value_json.value }}","unit_of_measurement":"W","device_class":"power","state_class":"measurement","availability_topic":"cpt/testhost/availability","expire_after":30,"origin":{"name":"computer-power-tracker","sw_version":"1.2.3","support_url":"https://github.com/fassnacht/computer-power-tracker"},"device":{"identifiers":["computer-power-tracker-testhost"],"name":"TestHost","manufacturer":"computer-power-tracker","model":"Linux X64","sw_version":"1.2.3"}}
            """,
            payload);
    }

    [Fact]
    public void Build_FanSensor_MatchesGoldenPayload_NoDeviceClass()
    {
        // Golden contract for the Fan mapping: HA has NO RPM/fan-speed sensor device
        // class (the closest, "speed", only supports velocity units — not RPM), so the
        // fan sensor publishes as a GENERIC sensor carrying unit_of_measurement "RPM" —
        // device_class omitted entirely (a wrong device_class is worse than none).
        var payload = HaDiscoveryConfigBuilder.Build(
            Sensor("fans-0.fan1", "Fan 1", SensorType.Fan),
            GoldenContext);

        Assert.Equal(
            """
            {"name":"Fan 1","unique_id":"cpt_testhost_fans-0.fan1","state_topic":"cpt/testhost/fans-0.fan1/state","value_template":"{{ value_json.value }}","unit_of_measurement":"RPM","state_class":"measurement","availability_topic":"cpt/testhost/availability","expire_after":30,"origin":{"name":"computer-power-tracker","sw_version":"1.2.3","support_url":"https://github.com/fassnacht/computer-power-tracker"},"device":{"identifiers":["computer-power-tracker-testhost"],"name":"TestHost","manufacturer":"computer-power-tracker","model":"Linux X64","sw_version":"1.2.3"}}
            """,
            payload);

        using var document = JsonDocument.Parse(payload);
        Assert.False(document.RootElement.TryGetProperty("device_class", out _));
    }

    [Theory]
    // The deliberate per-SensorType mapping decisions (ticket #5): unit, device_class
    // (null = omitted — no matching HA device class), state_class. Every enum value of
    // Cpt.Core.Sensors.SensorType is covered; a new enum value without a deliberate
    // mapping stays a generic sensor (the builder's defensive default).
    [InlineData(SensorType.Power, "W", "power", "measurement")]
    [InlineData(SensorType.Temperature, "°C", "temperature", "measurement")]
    [InlineData(SensorType.Fan, "RPM", null, "measurement")]
    [InlineData(SensorType.Voltage, "V", "voltage", "measurement")]
    public void Build_MapsEverySensorTypePerTheMappingTable(SensorType type, string unit, string? deviceClass, string stateClass)
    {
        var payload = HaDiscoveryConfigBuilder.Build(Sensor("cpu-0.x", "X", type), GoldenContext);
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;

        Assert.Equal(unit, root.GetProperty("unit_of_measurement").GetString());
        Assert.Equal(stateClass, root.GetProperty("state_class").GetString());

        if (deviceClass is null)
        {
            Assert.False(root.TryGetProperty("device_class", out _), "no matching HA device class → the field must be omitted");
        }
        else
        {
            Assert.Equal(deviceClass, root.GetProperty("device_class").GetString());
        }
    }

    [Fact]
    public void Build_ContainsAllRequiredDiscoveryFields()
    {
        // The HA spec's required/expected surface for a sensor discovery config: valid
        // JSON, name + unique_id + state_topic (the entity identity), the measurement
        // metadata, availability wiring and the device block (identifiers + name).
        var payload = HaDiscoveryConfigBuilder.Build(
            Sensor("gpu-0.core_power", "GPU Core Power", SensorType.Power),
            GoldenContext);

        using var document = JsonDocument.Parse(payload); // valid JSON or the test fails here
        var root = document.RootElement;

        Assert.Equal("GPU Core Power", root.GetProperty("name").GetString());
        Assert.Equal("cpt_testhost_gpu-0.core_power", root.GetProperty("unique_id").GetString());
        Assert.Equal("cpt/testhost/gpu-0.core_power/state", root.GetProperty("state_topic").GetString());
        Assert.Equal("{{ value_json.value }}", root.GetProperty("value_template").GetString());
        Assert.Equal("cpt/testhost/availability", root.GetProperty("availability_topic").GetString());
        Assert.Equal(30, root.GetProperty("expire_after").GetInt32());

        var origin = root.GetProperty("origin");
        Assert.Equal("computer-power-tracker", origin.GetProperty("name").GetString());
        Assert.Equal("1.2.3", origin.GetProperty("sw_version").GetString());
        Assert.Equal(SupportUrl, origin.GetProperty("support_url").GetString());

        var device = root.GetProperty("device");
        Assert.Equal("computer-power-tracker-testhost", device.GetProperty("identifiers")[0].GetString());
        Assert.Equal("TestHost", device.GetProperty("name").GetString());
        Assert.Equal("computer-power-tracker", device.GetProperty("manufacturer").GetString());
        Assert.Equal("Linux X64", device.GetProperty("model").GetString());
        Assert.Equal("1.2.3", device.GetProperty("sw_version").GetString());
    }

    [Fact]
    public void Build_UsesResolvedNameAndTopicKey_Phase4OverrideReady()
    {
        // Phase 4 seam (ticket #5/#6): the builder consumes the RESOLVED name + topic key
        // as explicit inputs — an override (sensor_filters.overrides: name, topic_key)
        // flows through every derived field: unique_id, state_topic, and (via the topic)
        // the discovery topic the publisher builds.
        var payload = HaDiscoveryConfigBuilder.Build(
            Sensor("cpu_power_custom", "Overridden Name", SensorType.Power),
            GoldenContext);

        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;

        Assert.Equal("Overridden Name", root.GetProperty("name").GetString());
        Assert.Equal("cpt_testhost_cpu_power_custom", root.GetProperty("unique_id").GetString());
        Assert.Equal("cpt/testhost/cpu_power_custom/state", root.GetProperty("state_topic").GetString());
    }

    [Fact]
    public void Build_WithoutSupportUrl_OmitsTheField()
    {
        var context = GoldenContext with { OriginSupportUrl = null };
        var payload = HaDiscoveryConfigBuilder.Build(Sensor("cpu-0.x", "X", SensorType.Power), context);

        using var document = JsonDocument.Parse(payload);
        Assert.False(document.RootElement.GetProperty("origin").TryGetProperty("support_url", out _));
    }

    [Fact]
    public void DiscoveryTopic_BuildsTheDesignedLayout()
    {
        // The README's MQTT topic layout: <discovery_prefix>/sensor/<host>/<sensor-key>/config
        // with the HA default prefix — host/key levels sanitized (C1 review: '.' becomes
        // '_', HA's discovery topic matcher only accepts [a-zA-Z0-9_-]).
        Assert.Equal(
            "homeassistant/sensor/testhost/cpu-0_package_power0/config",
            HaDiscoveryConfigBuilder.DiscoveryTopic("homeassistant", "testhost", "cpu-0.package_power0"));

        // A configured prefix is honored verbatim (trimmed).
        Assert.Equal(
            "ha/sensor/testhost/cpu-0_package_power0/config",
            HaDiscoveryConfigBuilder.DiscoveryTopic(" ha ", "testhost", "cpu-0.package_power0"));
    }

    [Fact]
    public void DiscoveryTopic_SanitizesDotsToUnderscores_InBothHostAndKeyLevels()
    {
        // C1 review: HA core's discovery topic matcher (mqtt/discovery.py TOPIC_MATCHER)
        // only accepts [a-zA-Z0-9_-] in the node_id/object_id levels — a dotted topic is
        // logged as "illegal discovery topic" and SILENTLY dropped (zero entities created).
        // Every sensor key carries one '.' separator and hostnames/device names may contain
        // dots, so BOTH discovery topic levels are sanitized; state_topic and unique_id
        // keep the raw dotted key (no character restriction there).
        Assert.Equal(
            "homeassistant/sensor/testhost/cpu-0_package_power0/config",
            HaDiscoveryConfigBuilder.DiscoveryTopic("homeassistant", "testhost", "cpu-0.package_power0"));

        // Dotted host/device_name (e.g. "FlorianMBP.local"): the node_id is sanitized
        // the same way (the case is preserved here — the production host segment is
        // already lowercased by MqttTopicLayout.SanitizeHostSegment, see the publisher
        // test for the end-to-end form).
        Assert.Equal(
            "homeassistant/sensor/FlorianMBP_local/cpu-0_key/config",
            HaDiscoveryConfigBuilder.DiscoveryTopic("homeassistant", "FlorianMBP.local", "cpu-0.key"));
    }

    [Fact]
    public void NormalizeDiscoveryPrefix_EmptyFallsBackToTheHaDefault()
    {
        Assert.Equal("homeassistant", HaDiscoveryConfigBuilder.NormalizeDiscoveryPrefix(""));
        Assert.Equal("homeassistant", HaDiscoveryConfigBuilder.NormalizeDiscoveryPrefix("   "));
        Assert.Equal("homeassistant", HaDiscoveryConfigBuilder.NormalizeDiscoveryPrefix(null));
        Assert.Equal("ha", HaDiscoveryConfigBuilder.NormalizeDiscoveryPrefix(" ha "));
    }

    [Fact]
    public void Build_NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => HaDiscoveryConfigBuilder.Build(null!, GoldenContext));
        Assert.Throws<ArgumentNullException>(() => HaDiscoveryConfigBuilder.Build(Sensor("k", "n", SensorType.Power), null!));
        Assert.Throws<ArgumentException>(() => HaDiscoveryConfigBuilder.DiscoveryTopic("homeassistant", "testhost", ""));
        Assert.Throws<ArgumentException>(() => HaDiscoveryConfigBuilder.DiscoveryTopic("homeassistant", " ", "cpu-0.key"));
    }

    [Fact]
    public void Build_RejectsBlankResolvedInputs()
    {
        // N1 review: fail fast instead of publishing a nameless entity / an empty topic
        // level — HA's failure mode on a broken config is silent, so a broken config must
        // never reach the broker.
        Assert.Throws<ArgumentException>(() => HaDiscoveryConfigBuilder.Build(Sensor("cpu-0.x", "", SensorType.Power), GoldenContext));
        Assert.Throws<ArgumentException>(() => HaDiscoveryConfigBuilder.Build(Sensor("cpu-0.x", "   ", SensorType.Power), GoldenContext));
        Assert.Throws<ArgumentNullException>(() => HaDiscoveryConfigBuilder.Build(Sensor("cpu-0.x", null!, SensorType.Power), GoldenContext));

        Assert.Throws<ArgumentException>(() => HaDiscoveryConfigBuilder.Build(Sensor("", "N", SensorType.Power), GoldenContext));
        Assert.Throws<ArgumentException>(() => HaDiscoveryConfigBuilder.Build(Sensor("   ", "N", SensorType.Power), GoldenContext));
        Assert.Throws<ArgumentNullException>(() => HaDiscoveryConfigBuilder.Build(Sensor(null!, "N", SensorType.Power), GoldenContext));
    }
}