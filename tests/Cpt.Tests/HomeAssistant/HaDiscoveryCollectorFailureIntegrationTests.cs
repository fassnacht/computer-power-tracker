using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.HomeAssistant;
using Cpt.Mqtt;
using Cpt.Tests.Mqtt;
using Cpt.Tests.Sampling;

namespace Cpt.Tests.HomeAssistant;

/// <summary>
/// Collector failure vs. vanished sensor (ticket #42) against MQTTnet's embedded broker:
/// while a collector is failing, the discovery layer's absence counting stays frozen —
/// NO empty (removal) payload reaches the broker for a sensor that is merely missing from
/// an incomplete cycle (its collector may well still report it once healthy), and once
/// collection is complete again the normal two-cycle grace window removes the genuinely
/// vanished sensor. Same infrastructure as <c>HaDiscoveryRemovalIntegrationTests</c>.
/// </summary>
public class HaDiscoveryCollectorFailureIntegrationTests
{
    private const string HostSegment = "testhost"; // tuning HostName "TestHost", sanitized
    private const string ClientId = "cpt-discovery-colfail";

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

    // Golden sanitized discovery topic (dots → '_' — HA's discovery-topic matcher): the
    // gpu topic is what the outage-phase assertions pin (the cpu config rides the same
    // first-connect burst but no assertion counts it).
    private static string GpuPowerTopic => $"homeassistant/sensor/{HostSegment}/gpu-0_core_power/config";

    [Fact]
    public async Task FailingCollector_NoRemovalDuringOutage_RemovalAfterRecovery()
    {
        var port = MqttTestInfrastructure.GetFreeTcpPort();
        var broker = await EmbeddedBroker.StartAsync(port);
        var mqttOptions = CreateOptions(port);
        var publisher = new MqttPublisher(mqttOptions, new CapturingPublisherLogger(), MqttTestInfrastructure.CreateTestTuning());
        var discovery = new HaDiscoveryPublisher(
            publisher, mqttOptions, new CollectorOptions { IntervalSeconds = 10 }, new CapturingDiscoveryLogger(), machineHostName: "TestHost");

        // Enqueue BEFORE starting: the sensors are tracked + their configs queued while
        // the publisher is still disconnected — a deterministic baseline (the same shape
        // as the removal test in HaDiscoveryRemovalIntegrationTests).
        publisher.Enqueue([CpuPower(), GpuPower()]);

        await publisher.StartAsync(CancellationToken.None);
        await discovery.StartAsync(CancellationToken.None);
        try
        {
            // Baseline: both real configs reach the broker. The pre-start Enqueue makes
            // the first connect's publish count DETERMINISTIC (the sibling reconnect
            // test's shape): the tracking path queued 2 configs while the publisher was
            // still disconnected (no live delegate yet — the drain can't publish), AND
            // the first connect re-queues ALL tracked configs (MqttPublisher raises
            // ConnectedAsync on the FIRST connect too) → exactly 2 configs per topic.
            // Wait for the FULL gpu burst (>= 2 — all the assertions below pin that
            // topic) BEFORE capturing counts: capturing mid-burst is load-dependent.
            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.CapturedDiscovery.Count(m => m.Topic == GpuPowerTopic) >= 2,
                timeoutMilliseconds: 5000,
                because: "the first-connect double-publish (tracking path + connect re-queue) should complete");

            var gpuCountBaseline = broker.CapturedDiscovery.Count(m => m.Topic == GpuPowerTopic);

            // THE OUTAGE (ticket #42): the gpu collector fails — the gpu sensor is absent
            // from three consecutive cycles (more than the grace window). Pre-#42 this
            // removed every entity of the failing collector at the broker, destroying HA
            // history for hardware that may well still exist.
            publisher.Enqueue(new SensorBatch([CpuPower()], ["hwmon"]));
            publisher.Enqueue(new SensorBatch([CpuPower()], ["hwmon"]));
            publisher.Enqueue(new SensorBatch([CpuPower()], ["hwmon"]));

            // Deterministic first line: the freeze held the removal back internally — no
            // empty payload was ever QUEUED (the drain loop publishes whatever is queued).
            Assert.DoesNotContain(discovery.PendingConfigs, c => c.Topic == GpuPowerTopic && c.Payload.Length == 0);
            Assert.Contains(discovery.TrackedSensors, s => s.Key == "gpu-0.core_power");

            // Broker-side quiet window: give the drain loop ample time — nothing about
            // the gpu sensor's config may change during the outage.
            await Task.Delay(500);
            Assert.Equal(gpuCountBaseline, broker.CapturedDiscovery.Count(m => m.Topic == GpuPowerTopic));
            Assert.DoesNotContain(broker.CapturedDiscovery, m => m.Topic == GpuPowerTopic && m.Payload.Length == 0);

            // THE RECOVERY: collection is complete again — the gpu sensor is still absent
            // (it genuinely vanished), so the full two-cycle grace window now applies and
            // the removal reaches the broker.
            publisher.Enqueue(new SensorBatch([CpuPower()], []));
            publisher.Enqueue(new SensorBatch([CpuPower()], []));

            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.CapturedDiscovery.Any(m => m.Topic == GpuPowerTopic && m.Payload.Length == 0 && m.Retain),
                timeoutMilliseconds: 5000,
                because: "the empty removal payload should reach the broker once collection is complete");

            Assert.DoesNotContain(discovery.TrackedSensors, s => s.Key == "gpu-0.core_power");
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
