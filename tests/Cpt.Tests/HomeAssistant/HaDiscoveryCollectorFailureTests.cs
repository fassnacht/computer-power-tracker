using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.HomeAssistant;
using Cpt.Mqtt;
using Cpt.Tests.Mqtt;
using Cpt.Tests.Sampling;
using Microsoft.Extensions.Logging;

namespace Cpt.Tests.HomeAssistant;

/// <summary>
/// Collector failure vs. vanished sensor (ticket #42) WITHOUT a broker: while a collector
/// failed, the discovery layer's absence counting (ghost-entity removal, ticket #6) is
/// FROZEN — a sensor missing from an incomplete cycle is not counted toward removal, so a
/// whole-collector failure can never remove every entity of that collector (destroying HA
/// history) even though the sensor may well still exist. Counting resumes on complete
/// cycles; presence in the batch (even an incomplete one) still tracks the sensor and
/// resets its counter. The suppression is Debug-logged when it holds an absence back —
/// the outage itself is already warned about every cycle by the sampling loop.
/// </summary>
public class HaDiscoveryCollectorFailureTests
{
    private const string CpuPowerKey = "cpu-0.package_power0";
    private const string GpuPowerKey = "gpu-0.core_power";

    // Golden sanitized discovery topic (dots → '_' — HA's discovery-topic matcher).
    private const string GpuPowerTopic = "homeassistant/sensor/testhost/gpu-0_core_power/config";

    private static MqttOptions CreateMqttOptions() => new()
    {
        Host = "127.0.0.1",
        Port = 1883,
        TopicPrefix = "cpt",
    };

    private static HardwareSensor CpuPower() =>
        SamplingTestDoubles.Sensor(CpuPowerKey, ComponentGroup.Cpu, SensorType.Power, 62.5, "CPU Package Power");

    private static HardwareSensor GpuPower() =>
        SamplingTestDoubles.Sensor(GpuPowerKey, ComponentGroup.Gpu, SensorType.Power, 285.0, "GPU Core Power");

    private static (HaDiscoveryPublisher Discovery, CapturingDiscoveryLogger Logger) CreateDiscovery()
    {
        var logger = new CapturingDiscoveryLogger();
        var publisher = new MqttPublisher(
            CreateMqttOptions(), new CapturingPublisherLogger(), MqttTestInfrastructure.CreateTestTuning());
        var discovery = new HaDiscoveryPublisher(
            publisher, CreateMqttOptions(), new CollectorOptions { IntervalSeconds = 10 }, logger, machineHostName: "TestHost");
        return (discovery, logger);
    }

    /// <summary>One cycle's batch: the given sensors, with the given failed-collector names.</summary>
    private static SensorBatch Batch(IReadOnlyList<HardwareSensor> sensors, params string[] failedCollectors) =>
        new(sensors, failedCollectors);

    // ---------------------------------------------------------------------
    // The issue's core scenario: a failing collector must not remove its sensors' entities
    // ---------------------------------------------------------------------

    [Fact]
    public void IncompleteCycle_FailedCollector_AbsentSensorIsNotRemoved()
    {
        var (discovery, _) = CreateDiscovery();
        discovery.TrackBatch(Batch([CpuPower(), GpuPower()])); // complete: both tracked
        Assert.Equal(2, discovery.TrackedSensors.Count);

        // The issue's scenario: the gpu collector fails and keeps failing — the gpu sensor
        // is absent from every cycle. Pre-#42 this removed the gpu entity after 2 cycles
        // (destroying HA history for hardware that may well still exist).
        discovery.TrackBatch(Batch([CpuPower()], "hwmon")); // incomplete: gpu absent — frozen
        discovery.TrackBatch(Batch([CpuPower()], "hwmon"));
        discovery.TrackBatch(Batch([CpuPower()], "hwmon")); // ≥ the grace window, still no removal

        Assert.Equal(2, discovery.TrackedSensors.Count); // the gpu sensor stays tracked
        Assert.DoesNotContain(discovery.PendingConfigs, c => c.Payload.Length == 0); // no removal queued
    }

    [Fact]
    public void IncompleteCycle_CountersFrozen_CompleteCyclesResumeCounting()
    {
        var (discovery, _) = CreateDiscovery();
        discovery.TrackBatch(Batch([CpuPower(), GpuPower()]));

        // One COMPLETE absent cycle: the counter advances to 1 (within the grace window).
        discovery.TrackBatch(Batch([CpuPower()]));

        // The outage starts mid-window: the counter is FROZEN at 1 — three more incomplete
        // absent cycles must not push it to the removal threshold.
        for (var i = 0; i < 3; i++)
        {
            discovery.TrackBatch(Batch([CpuPower()], "rapl"));
        }

        Assert.Equal(2, discovery.TrackedSensors.Count);
        Assert.DoesNotContain(discovery.PendingConfigs, c => c.Payload.Length == 0);

        // The outage ends: counting resumes — one more COMPLETE absent cycle reaches the
        // threshold (2) and the removal is queued (the gpu sensor is genuinely gone).
        discovery.TrackBatch(Batch([CpuPower()]));
        Assert.Single(discovery.TrackedSensors, s => s.Key == CpuPowerKey);
        Assert.Contains(discovery.PendingConfigs, c => c.Topic == GpuPowerTopic && c.Payload.Length == 0);
    }

    [Fact]
    public void IncompleteCycle_PresentSensor_StillTrackedAndPresenceResetsCounting()
    {
        var (discovery, _) = CreateDiscovery();
        discovery.TrackBatch(Batch([CpuPower(), GpuPower()]));

        // Presence during an INCOMPLETE cycle is real data: both sensors are tracked (the
        // failing collector is a different one — disjoint key spaces), and presence keeps
        // the absence counters at zero.
        discovery.TrackBatch(Batch([CpuPower(), GpuPower()], "hwmon"));
        Assert.Equal(2, discovery.TrackedSensors.Count);

        // Now the gpu sensor vanishes while the outage is still running: the absence is
        // frozen (counter stays 0) — no partial progress toward removal.
        discovery.TrackBatch(Batch([CpuPower()], "hwmon"));
        Assert.Equal(2, discovery.TrackedSensors.Count);
        Assert.DoesNotContain(discovery.PendingConfigs, c => c.Payload.Length == 0);

        // After the outage: the FULL two-complete-cycle window applies again (the frozen
        // counter left no head start).
        discovery.TrackBatch(Batch([CpuPower()])); // complete absent 1
        Assert.Equal(2, discovery.TrackedSensors.Count);
        discovery.TrackBatch(Batch([CpuPower()])); // complete absent 2 — removal
        Assert.Single(discovery.TrackedSensors, s => s.Key == CpuPowerKey);
    }

    // ---------------------------------------------------------------------
    // The suppression trace (Debug — the outage itself is warned per cycle by the loop)
    // ---------------------------------------------------------------------

    [Fact]
    public void Suppression_DbgLogged_WhenItHoldsAnAbsenceBack()
    {
        var (discovery, logger) = CreateDiscovery();
        discovery.TrackBatch(Batch([CpuPower(), GpuPower()]));

        // An incomplete cycle with a tracked sensor absent: the freeze holds something
        // back — Debug-logged, naming the failed collectors.
        discovery.TrackBatch(Batch([CpuPower()], "hwmon", "rapl"));
        var debug = Assert.Single(logger.Entries, e => e.Level == LogLevel.Debug);
        Assert.Contains("hwmon", debug.Message, StringComparison.Ordinal);
        Assert.Contains("rapl", debug.Message, StringComparison.Ordinal);
        Assert.Contains("suppress", debug.Message, StringComparison.OrdinalIgnoreCase);

        // A COMPLETE cycle counts the absence normally — no suppression log.
        discovery.TrackBatch(Batch([CpuPower()]));
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Debug); // unchanged

        // An incomplete cycle where EVERYTHING tracked is present: nothing was held back —
        // no log (the batch is merely incomplete, the freeze had nothing to do).
        discovery.TrackBatch(Batch([CpuPower(), GpuPower()], "hwmon"));
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Debug); // unchanged
    }

    // ---------------------------------------------------------------------
    // The seam end-to-end (publisher hand-off) + overload contracts
    // ---------------------------------------------------------------------

    [Fact]
    public void PublisherSeam_BatchCarryingFailures_ReachesSuppression()
    {
        var publisher = new MqttPublisher(
            CreateMqttOptions(), new CapturingPublisherLogger(), MqttTestInfrastructure.CreateTestTuning());
        var discovery = new HaDiscoveryPublisher(
            publisher, CreateMqttOptions(), new CollectorOptions { IntervalSeconds = 10 },
            new CapturingDiscoveryLogger(), machineHostName: "TestHost");

        // Complete cycle through the publisher: both sensors tracked + queued.
        publisher.Enqueue(Batch([CpuPower(), GpuPower()]));
        Assert.Equal(2, discovery.TrackedSensors.Count);

        // Incomplete cycles through the publisher: the failed-collector names reach the
        // observer — absence counting stays frozen (pre-#42: removal after 2 cycles).
        publisher.Enqueue(Batch([CpuPower()], "hwmon"));
        publisher.Enqueue(Batch([CpuPower()], "hwmon"));
        Assert.Equal(2, discovery.TrackedSensors.Count);
        Assert.DoesNotContain(discovery.PendingConfigs, c => c.Payload.Length == 0);

        // Complete cycles: counting resumes — removal after the full window.
        publisher.Enqueue(Batch([CpuPower()]));
        publisher.Enqueue(Batch([CpuPower()]));
        Assert.Single(discovery.TrackedSensors, s => s.Key == CpuPowerKey);
    }

    [Fact]
    public void PublisherSeam_PlainSensorList_CountsAsACompleteCycle()
    {
        // Backward compatibility (the shipped v0.4.0 seam): Enqueue(sensor list) is a
        // batch collected WITHOUT collector failures — the normal 2-cycle removal applies.
        var publisher = new MqttPublisher(
            CreateMqttOptions(), new CapturingPublisherLogger(), MqttTestInfrastructure.CreateTestTuning());
        var discovery = new HaDiscoveryPublisher(
            publisher, CreateMqttOptions(), new CollectorOptions { IntervalSeconds = 10 },
            new CapturingDiscoveryLogger(), machineHostName: "TestHost");

        publisher.Enqueue([CpuPower(), GpuPower()]);
        publisher.Enqueue([CpuPower()]);
        publisher.Enqueue([CpuPower()]);

        Assert.Single(discovery.TrackedSensors, s => s.Key == CpuPowerKey);
        Assert.Contains(discovery.PendingConfigs, c => c.Topic == GpuPowerTopic && c.Payload.Length == 0);
    }

    [Fact]
    public void TrackBatch_NullArguments_Throw()
    {
        var (discovery, _) = CreateDiscovery();
        Assert.Throws<ArgumentNullException>(() => discovery.TrackBatch(null!));
        Assert.Throws<ArgumentNullException>(() => discovery.TrackBatch(new SensorBatch(null!, [])));
    }
}
