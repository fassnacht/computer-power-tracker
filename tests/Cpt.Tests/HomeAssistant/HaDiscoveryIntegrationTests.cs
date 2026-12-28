using System.Text.Json;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.HomeAssistant;
using Cpt.Mqtt;
using Cpt.Tests.Mqtt;
using Cpt.Tests.Sampling;
using MQTTnet.Protocol;

namespace Cpt.Tests.HomeAssistant;

/// <summary>
/// Home Assistant discovery integration tests (ticket #5) against MQTTnet's embedded
/// broker (same infrastructure as <c>MqttPublisherIntegrationTests</c>): retained
/// discovery configs reach the broker for every published sensor with a spec-conform
/// payload, the states keep flowing (regression), ALL configs are re-published after a
/// reconnect, and a sensor first seen while connected gets its config immediately.
/// All tests use random free localhost ports and sub-second injected delays.
/// </summary>
public class HaDiscoveryIntegrationTests
{
    private const string HostSegment = "testhost"; // tuning HostName "TestHost", sanitized

    private static MqttOptions CreateOptions(int port, string clientId) => new()
    {
        // Literal loopback IPv4: never let "localhost" resolve to ::1 first (the test
        // broker binds IPv4 loopback only) — deterministic on every platform.
        Host = "127.0.0.1",
        Port = port,
        ClientId = clientId,
        TopicPrefix = "cpt",
        Qos = 1,
        Retain = true,
    };

    private static HardwareSensor CpuPower(string key = "cpu-0.package_power0", double value = 62.5) =>
        SamplingTestDoubles.Sensor(key, ComponentGroup.Cpu, SensorType.Power, value, "CPU Package Power");

    private static HardwareSensor MbTemp() =>
        SamplingTestDoubles.Sensor("motherboard-0.tmp0", ComponentGroup.Motherboard, SensorType.Temperature, 44.0, "MB Temp");

    private static HardwareSensor Fan() =>
        SamplingTestDoubles.Sensor("fans-0.fan1", ComponentGroup.Fans, SensorType.Fan, 1200, "Fan 1");

    private static HardwareSensor Voltage() =>
        SamplingTestDoubles.Sensor("voltages-0.v12", ComponentGroup.Voltages, SensorType.Voltage, 12.1, "+12V");

    /// <summary>
    /// The discovery topic for one SANITIZED object_id segment. C1 review: HA's
    /// discovery topic matcher (mqtt/discovery.py <c>TOPIC_MATCHER</c>) only accepts
    /// <c>[a-zA-Z0-9_-]</c> in the node_id/object_id levels — dots in sensor keys become
    /// <c>_</c> in the discovery topic (the state topic and unique_id keep the raw dotted
    /// key). Callers pass the sanitized form as a LITERAL so the expectation stays golden
    /// (never derived from the builder under test).
    /// </summary>
    private static string DiscoveryTopic(string sanitizedObjectId) => $"homeassistant/sensor/{HostSegment}/{sanitizedObjectId}/config";

    /// <summary>
    /// Full spec-conformance assertion for one captured discovery config: retained +
    /// configured QoS, the dot-free discovery-topic invariant, and every required
    /// payload field (name, unique_id, state_topic, value_template, unit, device_class
    /// when mapped, state_class, availability_topic, expire_after, device block). The
    /// exact topic is matched by the caller (golden literal).
    /// </summary>
    private static void AssertDiscoveryConfig(
        CapturedMessage message,
        string topicKey,
        string expectedName,
        string expectedUnit,
        string? expectedDeviceClass)
    {
        // C1 review: not a single dot in the discovery topic — HA's matcher would
        // silently drop the config. (The caller matched the exact golden topic; this
        // invariant guards every other call path.)
        Assert.DoesNotContain('.', message.Topic);
        Assert.True(message.Retain, "discovery configs are retained — HA discovers the entity from the retained config");
        Assert.Equal(MqttQualityOfServiceLevel.AtLeastOnce, message.Qos); // discovery uses the configured mqtt.qos

        using var document = JsonDocument.Parse(message.Payload); // valid JSON or this throws
        var root = document.RootElement;

        Assert.Equal(expectedName, root.GetProperty("name").GetString());
        Assert.Equal($"cpt_{HostSegment}_{topicKey}", root.GetProperty("unique_id").GetString());
        Assert.Equal($"cpt/{HostSegment}/{topicKey}/state", root.GetProperty("state_topic").GetString());
        Assert.Equal("{{ value_json.value }}", root.GetProperty("value_template").GetString());
        Assert.Equal(expectedUnit, root.GetProperty("unit_of_measurement").GetString());
        Assert.Equal("measurement", root.GetProperty("state_class").GetString());
        Assert.Equal($"cpt/{HostSegment}/availability", root.GetProperty("availability_topic").GetString());
        Assert.Equal(30, root.GetProperty("expire_after").GetInt32()); // 3× the 10 s test interval

        if (expectedDeviceClass is null)
        {
            Assert.False(root.TryGetProperty("device_class", out _), "no matching HA device class → the field must be omitted");
        }
        else
        {
            Assert.Equal(expectedDeviceClass, root.GetProperty("device_class").GetString());
        }

        var device = root.GetProperty("device");
        Assert.Equal($"computer-power-tracker-{HostSegment}", device.GetProperty("identifiers")[0].GetString());
        Assert.Equal("TestHost", device.GetProperty("name").GetString());
        Assert.False(string.IsNullOrWhiteSpace(device.GetProperty("manufacturer").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(device.GetProperty("model").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(device.GetProperty("sw_version").GetString()));
    }

    [Fact]
    public async Task Connect_PublishesRetainedDiscoveryConfigsForEveryPublishedSensor_StatesKeepFlowing()
    {
        var port = MqttTestInfrastructure.GetFreeTcpPort();
        var broker = await EmbeddedBroker.StartAsync(port);
        var mqttOptions = CreateOptions(port, "cpt-discovery-configs");
        var publisher = new MqttPublisher(mqttOptions, new CapturingPublisherLogger(), MqttTestInfrastructure.CreateTestTuning());
        var discovery = new HaDiscoveryPublisher(
            publisher, mqttOptions, new CollectorOptions { IntervalSeconds = 10 }, new CapturingDiscoveryLogger(), machineHostName: "TestHost");

        await publisher.StartAsync(CancellationToken.None);
        await discovery.StartAsync(CancellationToken.None);
        try
        {
            // One sensor per mapped SensorType value — the full mapping table end-to-end.
            publisher.Enqueue([CpuPower(), MbTemp(), Fan(), Voltage()]);

            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.CapturedDiscovery.Count >= 4,
                timeoutMilliseconds: 5000,
                because: "all four discovery configs should reach the broker");

            // M3 review: the aggregate count alone could theoretically be satisfied by
            // duplicates of fewer topics — assert that EVERY one of the four topics has
            // at least one config (golden sanitized topics: dots → '_').
            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.CapturedDiscovery.Count(m => m.Topic == DiscoveryTopic("cpu-0_package_power0")) >= 1
                   && broker.CapturedDiscovery.Count(m => m.Topic == DiscoveryTopic("motherboard-0_tmp0")) >= 1
                   && broker.CapturedDiscovery.Count(m => m.Topic == DiscoveryTopic("fans-0_fan1")) >= 1
                   && broker.CapturedDiscovery.Count(m => m.Topic == DiscoveryTopic("voltages-0_v12")) >= 1,
                timeoutMilliseconds: 5000,
                because: "every one of the four sensor topics must have at least one discovery config");

            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.CapturedStates.Count >= 4,
                timeoutMilliseconds: 5000,
                because: "all four sensor states should reach the broker (regression)");

            // The connect/enqueue race resolves either way (a config queued by the
            // tracking path or re-queued by the connect path) — every captured config for
            // a topic must carry the full spec-conform payload (they are deterministic).
            foreach (var message in broker.CapturedDiscovery)
            {
                switch (message.Topic)
                {
                    case var t when t == DiscoveryTopic("cpu-0_package_power0"):
                        AssertDiscoveryConfig(message, "cpu-0.package_power0", "CPU Package Power", "W", "power");
                        break;
                    case var t when t == DiscoveryTopic("motherboard-0_tmp0"):
                        AssertDiscoveryConfig(message, "motherboard-0.tmp0", "MB Temp", "°C", "temperature");
                        break;
                    case var t when t == DiscoveryTopic("fans-0_fan1"):
                        AssertDiscoveryConfig(message, "fans-0.fan1", "Fan 1", "RPM", null); // no HA device class for RPM
                        break;
                    case var t when t == DiscoveryTopic("voltages-0_v12"):
                        AssertDiscoveryConfig(message, "voltages-0.v12", "+12V", "V", "voltage");
                        break;
                    default:
                        Assert.Fail($"Unexpected discovery topic: {message.Topic}");
                        break;
                }
            }

            // Regression: the states themselves still flow with their values.
            var cpuState = Assert.Single(broker.CapturedStates, s => s.Topic == "cpt/testhost/cpu-0.package_power0/state");
            Assert.Contains("\"value\":62.5", cpuState.Payload, StringComparison.Ordinal);
        }
        finally
        {
            await discovery.StopAsync(CancellationToken.None);
            await publisher.StopAsync(CancellationToken.None);
            publisher.Dispose();
            await broker.DisposeAsync();
        }
    }

    [Fact]
    public async Task Reconnect_RePublishesAllDiscoveryConfigs_NewSensorsPublishImmediately()
    {
        var port = MqttTestInfrastructure.GetFreeTcpPort();
        var broker = await EmbeddedBroker.StartAsync(port);
        var mqttOptions = CreateOptions(port, "cpt-discovery-reconnect");
        var publisher = new MqttPublisher(mqttOptions, new CapturingPublisherLogger(), MqttTestInfrastructure.CreateTestTuning());
        var discovery = new HaDiscoveryPublisher(
            publisher, mqttOptions, new CollectorOptions { IntervalSeconds = 10 }, new CapturingDiscoveryLogger(), machineHostName: "TestHost");

        // Enqueue BEFORE starting: the sensors are tracked + their configs queued while
        // the publisher is still disconnected (the realistic "broker not up yet" case),
        // which makes the first connect's publish count DETERMINISTIC: the tracking path
        // queued 2 configs and the connect path re-queues all 2 tracked sensors → exactly
        // 2 configs per topic after the first connect. (The connect/enqueue race in the
        // other direction would make counts ambiguous — see the tolerant assertions in
        // the first test.)
        publisher.Enqueue([CpuPower(), MbTemp()]);

        await publisher.StartAsync(CancellationToken.None);
        await discovery.StartAsync(CancellationToken.None);
        try
        {
            // First connect: both configs arrive (tracking path + connect re-queue).
            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.CapturedDiscovery.Count(m => m.Topic == DiscoveryTopic("cpu-0_package_power0")) >= 2
                   && broker.CapturedDiscovery.Count(m => m.Topic == DiscoveryTopic("motherboard-0_tmp0")) >= 2,
                timeoutMilliseconds: 5000,
                because: "both discovery configs should reach the broker after the first connect");

            // Force an unexpected disconnect broker-side (the LWT/reconnect machinery from
            // the existing publisher tests): the publisher reconnects and MUST re-publish
            // ALL tracked discovery configs (the ticket's re-publish requirement).
            await broker.DisconnectClientAsync("cpt-discovery-reconnect");

            // Reconnect marker first (the second 'online' announcement), then the
            // re-published configs: the baseline above was exactly 2 per topic, so the
            // re-publish pushes every topic past 2.
            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.CapturedAvailability.Count(m => m.Payload == MqttTopicLayout.OnlinePayload) >= 2,
                timeoutMilliseconds: 8000,
                because: "the publisher should reconnect after the forced disconnect");
            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.CapturedDiscovery.Count(m => m.Topic == DiscoveryTopic("cpu-0_package_power0")) > 2
                   && broker.CapturedDiscovery.Count(m => m.Topic == DiscoveryTopic("motherboard-0_tmp0")) > 2,
                timeoutMilliseconds: 8000,
                because: "the reconnect should re-publish every discovery config");

            // A sensor first seen while CONNECTED gets its config immediately (not only
            // at the next connect) — the tracking path publishes through the live delegate.
            publisher.Enqueue([Voltage()]);
            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.CapturedDiscovery.Any(m => m.Topic == DiscoveryTopic("voltages-0_v12")),
                timeoutMilliseconds: 5000,
                because: "the new sensor's config should publish right away");

            // Regression: states keep flowing across the reconnect.
            publisher.Enqueue([CpuPower(value: 55.0)]);
            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.CapturedStates.Count >= 3,
                timeoutMilliseconds: 5000,
                because: "the states should still reach the broker after the reconnect");
        }
        finally
        {
            await discovery.StopAsync(CancellationToken.None);
            await publisher.StopAsync(CancellationToken.None);
            publisher.Dispose();
            await broker.DisposeAsync();
        }
    }
}