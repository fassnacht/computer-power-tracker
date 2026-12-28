using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.HomeAssistant;
using Cpt.Mqtt;
using Cpt.Tests.Mqtt;
using Cpt.Tests.Sampling;

namespace Cpt.Tests.HomeAssistant;

/// <summary>
/// Ghost-entity removal (ticket #6) against MQTTnet's embedded broker: a vanished
/// sensor's removal reaches the broker as an EMPTY RETAINED payload on its discovery
/// config topic (Home Assistant's documented removal mechanism — "To remove the
/// component, publish an empty string to the discovery topic",
/// https://www.home-assistant.io/integrations/mqtt/), and the reconnect re-publish does
/// NOT resurrect the removed sensor (it is gone from the tracked set the re-publish
/// enumerates). Same infrastructure as <c>HaDiscoveryIntegrationTests</c>.
/// </summary>
public class HaDiscoveryRemovalIntegrationTests
{
    private const string HostSegment = "testhost"; // tuning HostName "TestHost", sanitized
    private const string ClientId = "cpt-discovery-removal";

    private static MqttOptions CreateOptions(int port) => new()
    {
        // Literal loopback IPv4: never let "localhost" resolve to ::1 first (the test
        // broker binds IPv4 loopback only) — deterministic on every platform.
        Host = "127.0.0.1",
        Port = port,
        ClientId = ClientId,
        TopicPrefix = "cpt",
        Qos = 1,
        Retain = true,
    };

    private static HardwareSensor CpuPower() =>
        SamplingTestDoubles.Sensor("cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 62.5, "CPU Package Power");

    private static HardwareSensor GpuPower() =>
        SamplingTestDoubles.Sensor("gpu-0.core_power", ComponentGroup.Gpu, SensorType.Power, 285.0, "GPU Core Power");

    // Golden sanitized discovery topics (dots → '_' — HA's discovery-topic matcher).
    private static string CpuTopic => $"homeassistant/sensor/{HostSegment}/cpu-0_package_power0/config";
    private static string GpuPowerTopic => $"homeassistant/sensor/{HostSegment}/gpu-0_core_power/config";

    [Fact]
    public async Task VanishedSensor_EmptyRetainedPayloadReachesBroker_ReconnectDoesNotResurrect()
    {
        var port = MqttTestInfrastructure.GetFreeTcpPort();
        var broker = await EmbeddedBroker.StartAsync(port);
        var mqttOptions = CreateOptions(port);
        var publisher = new MqttPublisher(mqttOptions, new CapturingPublisherLogger(), MqttTestInfrastructure.CreateTestTuning());
        var discovery = new HaDiscoveryPublisher(
            publisher, mqttOptions, new CollectorOptions { IntervalSeconds = 10 }, new CapturingDiscoveryLogger(), machineHostName: "TestHost");

        // Enqueue BEFORE starting: the sensors are tracked + their configs queued while
        // the publisher is still disconnected — a deterministic baseline (the same shape
        // as the reconnect test in HaDiscoveryIntegrationTests).
        publisher.Enqueue([CpuPower(), GpuPower()]);

        await publisher.StartAsync(CancellationToken.None);
        await discovery.StartAsync(CancellationToken.None);
        try
        {
            // Baseline: both real configs reach the broker.
            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.CapturedDiscovery.Any(m => m.Topic == CpuTopic && m.Payload.Length > 0)
                     && broker.CapturedDiscovery.Any(m => m.Topic == GpuPowerTopic && m.Payload.Length > 0),
                timeoutMilliseconds: 5000,
                because: "both discovery configs should reach the broker");

            // The gpu sensor vanishes: two consecutive absent cycles (the grace window) confirm
            // it is really gone → the removal is queued.
            publisher.Enqueue([CpuPower()]);
            publisher.Enqueue([CpuPower()]);

            // HA's documented removal mechanism: an EMPTY payload (retained — configs are
            // always retained) on the gpu sensor's discovery config topic.
            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.CapturedDiscovery.Any(m => m.Topic == GpuPowerTopic && m.Payload.Length == 0 && m.Retain),
                timeoutMilliseconds: 5000,
                because: "the empty removal payload should reach the broker");

            // Snapshots AFTER the removal landed: no further gpu config can be in flight
            // (the gpu sensor is no longer tracked; the reconnect has not happened yet).
            var gpuCountAfterRemoval = broker.CapturedDiscovery.Count(m => m.Topic == GpuPowerTopic);
            var cpuCountBeforeReconnect = broker.CapturedDiscovery.Count(m => m.Topic == CpuTopic);

            // Reconnect: the still-tracked sensor's config is re-published ...
            await broker.DisconnectClientAsync(ClientId);
            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.CapturedAvailability.Count(m => m.Payload == MqttTopicLayout.OnlinePayload) >= 2,
                timeoutMilliseconds: 8000,
                because: "the publisher should reconnect after the forced disconnect");
            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.CapturedDiscovery.Count(m => m.Topic == CpuTopic) > cpuCountBeforeReconnect,
                timeoutMilliseconds: 8000,
                because: "the reconnect should re-publish the still-tracked config");

            // ... but the REMOVED sensor is not resurrected: its topic gained nothing
            // since the removal (the re-publish enumerates the tracked set, which no
            // longer contains the gpu sensor).
            Assert.Equal(gpuCountAfterRemoval, broker.CapturedDiscovery.Count(m => m.Topic == GpuPowerTopic));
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