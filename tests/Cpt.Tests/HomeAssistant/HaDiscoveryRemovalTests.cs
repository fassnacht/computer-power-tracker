using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.HomeAssistant;
using Cpt.Mqtt;
using Cpt.Tests.Mqtt;
using Cpt.Tests.Sampling;
using Microsoft.Extensions.Logging;

namespace Cpt.Tests.HomeAssistant;

/// <summary>
/// Ghost-entity removal + per-sensor isolation (ticket #6 / review R1) WITHOUT a broker:
/// a vanished sensor's discovery config is removed after the grace window (EMPTY retained
/// payload on its config topic — HA's documented removal mechanism) and dropped from
/// tracking (the reconnect re-queue cannot resurrect it), while one malformed sensor —
/// blank resolved name/topic key — is skipped for itself alone (Warning on the first
/// occurrence of an episode, Debug on repeats, reset on recovery) and never poisons the
/// batch's other sensors. The broker-side proof lives in
/// <c>HaDiscoveryRemovalIntegrationTests</c>.
/// </summary>
public class HaDiscoveryRemovalTests
{
    private const string CpuPowerKey = "cpu-0.package_power0";
    private const string GpuPowerKey = "gpu-0.core_power";
    private const string GpuPowerTopic = "homeassistant/sensor/testhost/gpu-0_core_power/config";

    private static MqttOptions CreateMqttOptions() => new()
    {
        Host = "127.0.0.1",
        Port = 1883,
        TopicPrefix = "cpt",
    };

    private static HardwareSensor CpuPower() =>
        SamplingTestDoubles.Sensor(CpuPowerKey, ComponentGroup.Cpu, SensorType.Power, 62.5, "CPU Package Power");

    private static HardwareSensor GpuPower(string? name = "GPU Core Power") =>
        SamplingTestDoubles.Sensor(GpuPowerKey, ComponentGroup.Gpu, SensorType.Power, 285.0, name);

    private static (HaDiscoveryPublisher Discovery, CapturingDiscoveryLogger Logger) CreateDiscovery()
    {
        var logger = new CapturingDiscoveryLogger();
        var publisher = new MqttPublisher(
            CreateMqttOptions(), new CapturingPublisherLogger(), MqttTestInfrastructure.CreateTestTuning());
        var discovery = new HaDiscoveryPublisher(
            publisher, CreateMqttOptions(), new CollectorOptions { IntervalSeconds = 10 }, logger, machineHostName: "TestHost");
        return (discovery, logger);
    }

    // ---------------------------------------------------------------------
    // Ghost-entity removal (vanish → grace → empty retained payload + drop from tracking)
    // ---------------------------------------------------------------------

    [Fact]
    public void Vanish_AfterTwoAbsentCycles_QueuesTheEmptyRetainedRemovalConfig()
    {
        var (discovery, _) = CreateDiscovery();
        discovery.TrackSensors([CpuPower(), GpuPower()]);
        Assert.Equal(2, discovery.TrackedSensors.Count);

        // Absent cycle 1 — within the grace window (VanishRemovalGraceCycles = 2): the
        // collectors skip unreadable readings per cycle by design, so one hiccup must not
        // churn the entity registry.
        discovery.TrackSensors([CpuPower()]);
        Assert.Equal(2, discovery.TrackedSensors.Count);
        Assert.DoesNotContain(discovery.PendingConfigs, c => c.Payload.Length == 0);

        // Absent cycle 2 — confirmed gone: the removal config (EMPTY payload on the
        // config topic — HA's documented removal mechanism) is queued, and the sensor is
        // dropped from tracking so the reconnect re-queue cannot resurrect it.
        discovery.TrackSensors([CpuPower()]);
        var removal = Assert.Single(discovery.PendingConfigs, c => c.Topic == GpuPowerTopic && c.Payload == "");
        Assert.NotNull(removal);
        Assert.Single(discovery.TrackedSensors, s => s.Key == CpuPowerKey); // the gpu sensor is gone, the cpu stays

        // The removal happens ONCE — the dropped sensor is no longer enumerated.
        var pendingAfterRemoval = discovery.PendingConfigs.Count;
        discovery.TrackSensors([CpuPower()]);
        Assert.Equal(pendingAfterRemoval, discovery.PendingConfigs.Count);
    }

    [Fact]
    public void Vanish_ReturnWithinGrace_ResetsTheCounter()
    {
        var (discovery, _) = CreateDiscovery();
        discovery.TrackSensors([CpuPower(), GpuPower()]);

        discovery.TrackSensors([CpuPower()]);        // absent 1
        discovery.TrackSensors([CpuPower(), GpuPower()]); // back — the counter resets
        discovery.TrackSensors([CpuPower()]);        // absent 1 again (not 2)

        Assert.Equal(2, discovery.TrackedSensors.Count);
        Assert.DoesNotContain(discovery.PendingConfigs, c => c.Payload.Length == 0);

        discovery.TrackSensors([CpuPower()]); // absent 2 — removal now
        Assert.Single(discovery.PendingConfigs, c => c.Topic == GpuPowerTopic && c.Payload == "");
        // (the original gpu config is still queued too — the drain loop has not run.)
    }

    // ---------------------------------------------------------------------
    // R1 — per-sensor isolation of malformed resolved inputs
    // ---------------------------------------------------------------------

    [Fact]
    public void R1_BlankName_SkipsOnlyThatSensor_TheBatchStaysIntact()
    {
        var (discovery, logger) = CreateDiscovery();

        // One malformed sensor (blank resolved name — reachable via YAML overrides) in a
        // batch of healthy sensors: the healthy one is tracked + queued as usual, the
        // malformed one is skipped for ITSELF alone.
        discovery.TrackSensors([CpuPower(), GpuPower(name: "   ")]);

        Assert.Single(discovery.TrackedSensors, s => s.Key == CpuPowerKey);
        var config = Assert.Single(discovery.PendingConfigs);
        Assert.Equal("homeassistant/sensor/testhost/cpu-0_package_power0/config", config.Topic);
        Assert.NotEqual("", config.Payload); // a real config, not a removal

        var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains(GpuPowerKey, warning.Message, StringComparison.Ordinal);
        Assert.Contains("malformed", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void R1_StateChangeLogging_WarnOncePerEpisode_DebugOnRepeats_ResetOnRecovery()
    {
        var (discovery, logger) = CreateDiscovery();

        // Episode 1: Warning on the first occurrence, Debug on the repeats.
        discovery.TrackSensors([CpuPower(), GpuPower(name: "")]);
        discovery.TrackSensors([CpuPower(), GpuPower(name: "")]);
        discovery.TrackSensors([CpuPower(), GpuPower(name: "")]);

        var warnings = logger.Entries
            .Where(e => e.Level == LogLevel.Warning && e.Message.Contains(GpuPowerKey, StringComparison.Ordinal))
            .ToList();
        Assert.Single(warnings);
        Assert.Equal(2, logger.Entries.Count(
            e => e.Level == LogLevel.Debug && e.Message.Contains(GpuPowerKey, StringComparison.Ordinal)));

        // Recovery: the sensor is healthy again — the episode resets...
        discovery.TrackSensors([CpuPower(), GpuPower()]);
        Assert.Equal(2, discovery.TrackedSensors.Count);

        // ...so a NEW episode warns again (the state-change pattern, not a permanent mute).
        discovery.TrackSensors([CpuPower(), GpuPower(name: "")]);
        Assert.Equal(2, logger.Entries.Count(
            e => e.Level == LogLevel.Warning && e.Message.Contains(GpuPowerKey, StringComparison.Ordinal)));
    }

    [Fact]
    public void R1_MalformedWhilePresent_KeepsTheLastKnownGoodEntry()
    {
        var (discovery, logger) = CreateDiscovery();
        discovery.TrackSensors([GpuPower()]); // healthy, tracked + queued

        // The sensor turns malformed mid-run but is STILL PRESENT in the batch: its
        // last-known-good tracked entry survives (the reconnect re-publish keeps working),
        // and presence cancels any removal counting.
        discovery.TrackSensors([GpuPower(name: "")]);

        Assert.Single(discovery.TrackedSensors);
        Assert.Equal("GPU Core Power", discovery.TrackedSensors[GpuPowerKey].Name); // last-known-good inputs
        Assert.Single(discovery.PendingConfigs); // only the original config — nothing new queued
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning); // the episode started
    }

    [Fact]
    public void R1_BlankTopicKey_IsIsolatedToo()
    {
        // Defense in depth: the filter pipeline already falls back to the raw key on an
        // invalid/blank topic_key override, but the publisher validates against the
        // builder's fail-fast contract on BOTH fields — a blank topic level (which would
        // create an empty discovery topic node) never reaches the config builder.
        var (discovery, logger) = CreateDiscovery();
        var emptyKeySensor = SamplingTestDoubles.Sensor("", ComponentGroup.Gpu, SensorType.Power, 1.0, "Empty Key");

        discovery.TrackSensors([CpuPower(), emptyKeySensor]);

        Assert.Single(discovery.TrackedSensors, s => s.Key == CpuPowerKey);
        Assert.Single(discovery.PendingConfigs); // only the cpu config
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
    }
}