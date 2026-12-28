using System.Text.Json;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.HomeAssistant;
using Cpt.Mqtt;
using Cpt.Tests.Mqtt;
using Cpt.Tests.Sampling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cpt.Tests.HomeAssistant;

/// <summary>
/// Captures every logged event for the <see cref="HaDiscoveryPublisher"/> category (same
/// no-mocking pattern as <see cref="CapturingPublisherLogger"/>).
/// </summary>
internal sealed class CapturingDiscoveryLogger : ILogger<HaDiscoveryPublisher>
{
    private readonly List<(LogLevel Level, string Message)> _entries = [];
    private readonly Lock _lock = new();

    public IReadOnlyList<(LogLevel Level, string Message)> Entries
    {
        get
        {
            lock (_lock)
            {
                return _entries.ToList();
            }
        }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_lock)
        {
            _entries.Add((logLevel, formatter(state, exception)));
        }
    }
}

/// <summary>
/// Discovery publisher unit tests (ticket #5) WITHOUT a broker: the sensor tracking via
/// the MQTT publisher's batch-observer seam (new-sensor queuing, no duplicates), the
/// resolved device/layout context (identity seam, expire_after derivation, device block
/// inputs) and the DI registration rules. The full connect/re-publish loop lives in
/// <c>HaDiscoveryIntegrationTests</c> (EmbeddedBroker).
/// </summary>
public class HaDiscoveryPublisherTests
{
    private const string CpuPowerKey = "cpu-0.package_power0";
    private const string GpuPowerKey = "gpu-0.core_power";
    private const string StoragePowerKey = "storage-0.nvme0_power";

    private static MqttOptions CreateMqttOptions(string deviceName = "") => new()
    {
        Host = "127.0.0.1",
        Port = 1883,
        TopicPrefix = "cpt",
        DeviceName = deviceName,
    };

    private static CollectorOptions CreateCollectorOptions(int intervalSeconds = 10) => new()
    {
        IntervalSeconds = intervalSeconds,
    };

    private static MqttPublisher CreateMqttPublisher() =>
        new(CreateMqttOptions(), new CapturingPublisherLogger(), MqttTestInfrastructure.CreateTestTuning());

    private static HaDiscoveryPublisher CreateDiscovery(MqttPublisher publisher, string deviceName = "", int intervalSeconds = 10) =>
        new(publisher, CreateMqttOptions(deviceName), CreateCollectorOptions(intervalSeconds), new CapturingDiscoveryLogger(), machineHostName: "TestHost");

    // Ticket #45: every collected sensor is power — the group follows the key's prefix.
    private static HardwareSensor Sensor(string key, string name) =>
        SamplingTestDoubles.Sensor(
            key,
            key.StartsWith("gpu-", StringComparison.Ordinal) ? ComponentGroup.Gpu
                : key.StartsWith("storage-", StringComparison.Ordinal) ? ComponentGroup.Storage
                : ComponentGroup.Cpu,
            SensorType.Power,
            1.0,
            name);

    [Fact]
    public void TrackSensors_ViaPublisherSeam_QueuesConfigsForNewSensorsOnly()
    {
        var publisher = CreateMqttPublisher();
        var discovery = CreateDiscovery(publisher);

        // First cycle: every sensor is new → one config per sensor, queued for publishing.
        publisher.Enqueue([Sensor(CpuPowerKey, "CPU Package Power"), Sensor(GpuPowerKey, "GPU Core Power")]);
        Assert.Equal(2, discovery.PendingConfigCount);
        Assert.Equal(2, discovery.TrackedSensors.Count);

        // Repeated cycles: the same keys must NOT re-queue (the broker retains the configs;
        // re-publishing happens on connect, not per cycle).
        publisher.Enqueue([Sensor(CpuPowerKey, "CPU Package Power"), Sensor(GpuPowerKey, "GPU Core Power")]);
        Assert.Equal(2, discovery.PendingConfigCount);

        // A new sensor joins: exactly its config is queued.
        publisher.Enqueue([Sensor(CpuPowerKey, "CPU Package Power"), Sensor(StoragePowerKey, "NVMe 0 Power")]);
        Assert.Equal(3, discovery.PendingConfigCount);
        Assert.Equal(3, discovery.TrackedSensors.Count);

        // The queued configs carry the designed topics + the resolved sensor inputs
        // (C1 review: the discovery topic's key level is sanitized, '.' → '_').
        var storageConfig = discovery.PendingConfigs.Single(c => c.Topic == "homeassistant/sensor/testhost/storage-0_nvme0_power/config");
        using (var document = JsonDocument.Parse(storageConfig.Payload))
        {
            var root = document.RootElement;
            Assert.Equal("NVMe 0 Power", root.GetProperty("name").GetString());
            Assert.Equal("cpt_testhost_storage-0.nvme0_power", root.GetProperty("unique_id").GetString());
            Assert.Equal("cpt/testhost/storage-0.nvme0_power/state", root.GetProperty("state_topic").GetString());
        }
    }

    [Fact]
    public void Context_ResolvesFromTheSharedIdentitySeam()
    {
        // No device_name: the machine hostname (pinned "TestHost" in tests) — the SAME
        // seam as the MQTT client-id derivation (DeviceIdentity).
        var publisher = CreateMqttPublisher();
        var discovery = CreateDiscovery(publisher);
        var context = discovery.Context;

        Assert.Equal("testhost", context.HostSegment);
        Assert.Equal("computer-power-tracker-testhost", context.DeviceIdentifier);
        Assert.Equal("TestHost", context.DeviceName);
        Assert.Equal("computer-power-tracker", context.Manufacturer);
        Assert.Equal("computer-power-tracker", context.OriginName);
        Assert.Equal("cpt", context.TopicPrefix);
        Assert.False(string.IsNullOrWhiteSpace(context.SwVersion), "sw_version comes from the assembly informational version");
        var osFamily = context.Model.Split(' ')[0];
        Assert.Contains(osFamily, new[] { "Linux", "Windows", "Other" }, StringComparer.Ordinal); // OS family + arch, e.g. "Linux X64"

        // mqtt.device_name: replaces the hostname everywhere (segment, identifier, name).
        var namedPublisher = CreateMqttPublisher();
        var named = new HaDiscoveryPublisher(
            namedPublisher,
            CreateMqttOptions(deviceName: "Work Laptop! @Home"),
            CreateCollectorOptions(),
            new CapturingDiscoveryLogger(),
            machineHostName: "TestHost");

        Assert.Equal("work_laptop_home", named.Context.HostSegment);
        Assert.Equal("computer-power-tracker-work_laptop_home", named.Context.DeviceIdentifier);
        Assert.Equal("Work Laptop! @Home", named.Context.DeviceName); // display name: the raw friendly value
    }

    [Theory]
    // expire_after (ticket #5): ~3× the sampling interval with a 30 s floor; the config
    // validates interval ≥ 1 but allows up to int.MaxValue (3× would overflow — clamped).
    [InlineData(1, 30)]   // floor dominates
    [InlineData(10, 30)]  // 3×10 = 30 = floor
    [InlineData(20, 60)]
    [InlineData(100, 300)]
    [InlineData(int.MaxValue, int.MaxValue)] // clamped, never negative
    public void ComputeExpireAfterSeconds_FollowsTheDocumentedRule(int intervalSeconds, int expected) =>
        Assert.Equal(expected, HaDiscoveryPublisher.ComputeExpireAfterSeconds(intervalSeconds));

    [Fact]
    public void Context_ExpirationDerivesFromTheSamplingInterval()
    {
        var publisher = CreateMqttPublisher();
        Assert.Equal(30, CreateDiscovery(publisher, intervalSeconds: 10).Context.ExpireAfterSeconds);
        Assert.Equal(60, CreateDiscovery(publisher, intervalSeconds: 20).Context.ExpireAfterSeconds);
        Assert.Equal(30, CreateDiscovery(publisher, intervalSeconds: 1).Context.ExpireAfterSeconds); // floor
    }

    [Fact]
    public void Constructor_NullArguments_Throw()
    {
        var publisher = CreateMqttPublisher();
        var logger = new CapturingDiscoveryLogger();
        var mqttOptions = CreateMqttOptions();
        var collectorOptions = CreateCollectorOptions();

        Assert.Throws<ArgumentNullException>(() => new HaDiscoveryPublisher(null!, mqttOptions, collectorOptions, logger, "TestHost"));
        Assert.Throws<ArgumentNullException>(() => new HaDiscoveryPublisher(publisher, null!, collectorOptions, logger, "TestHost"));
        Assert.Throws<ArgumentNullException>(() => new HaDiscoveryPublisher(publisher, mqttOptions, null!, logger, "TestHost"));
        Assert.Throws<ArgumentNullException>(() => new HaDiscoveryPublisher(publisher, mqttOptions, collectorOptions, null!, "TestHost"));
        Assert.Throws<ArgumentNullException>(() => new HaDiscoveryPublisher(publisher, mqttOptions, collectorOptions, logger, null!));
        // NOTE: an empty/whitespace hostname must NOT throw (review M2) — it degrades to
        // the "unknown" host segment; see EmptyMachineHostName_DegradesToTheUnknownHostSegment.

        Assert.Throws<ArgumentNullException>(() => CreateDiscovery(publisher).TrackSensors(null!));
    }

    [Fact]
    public void EmptyMachineHostName_DegradesToTheUnknownHostSegment_InsteadOfThrowing()
    {
        // Review M2: startup must not fail on an empty hostname — the identity seam
        // degrades exactly like the pre-#5 behavior (SanitizeHostSegment → "unknown").
        var publisher = CreateMqttPublisher();
        var discovery = new HaDiscoveryPublisher(
            publisher, CreateMqttOptions(), CreateCollectorOptions(), new CapturingDiscoveryLogger(), machineHostName: "");

        Assert.Equal(MqttTopicLayout.FallbackHostSegment, discovery.Context.HostSegment);
        Assert.Equal("computer-power-tracker-" + MqttTopicLayout.FallbackHostSegment, discovery.Context.DeviceIdentifier);
        Assert.Equal("", discovery.Context.DeviceName); // no device_name: the raw (empty) hostname is the display name

        // With mqtt.device_name set, the hostname is irrelevant — no throw, device_name wins.
        var named = new HaDiscoveryPublisher(
            publisher,
            CreateMqttOptions(deviceName: "My Laptop"),
            CreateCollectorOptions(),
            new CapturingDiscoveryLogger(),
            machineHostName: "  ");
        Assert.Equal("my_laptop", named.Context.HostSegment);
        Assert.Equal("My Laptop", named.Context.DeviceName);
    }

    [Fact]
    public void DottedDeviceName_SanitizesTheDiscoveryTopicNodeSegment_KeepingRawKeyPayloads()
    {
        // Review C1 end-to-end: device_name "FlorianMBP.local" → the host segment is
        // lowercased by the existing sanitizer ("florianmbp.local", #4 behavior) and the
        // discovery topic's node_id becomes "florianmbp_local" (dots are illegal in HA's
        // discovery topic matcher). The state topic and unique_id keep the dotted form —
        // HA subscribes to the exact state-topic string, unique ids accept any characters.
        var publisher = CreateMqttPublisher();
        var discovery = new HaDiscoveryPublisher(
            publisher,
            CreateMqttOptions(deviceName: "FlorianMBP.local"),
            CreateCollectorOptions(),
            new CapturingDiscoveryLogger(),
            machineHostName: "TestHost");

        Assert.Equal("florianmbp.local", discovery.Context.HostSegment);

        publisher.Enqueue([Sensor(CpuPowerKey, "CPU Package Power")]);
        var config = Assert.Single(discovery.PendingConfigs);
        Assert.Equal("homeassistant/sensor/florianmbp_local/cpu-0_package_power0/config", config.Topic);

        using (var document = JsonDocument.Parse(config.Payload))
        {
            var root = document.RootElement;
            Assert.Equal("cpt_florianmbp.local_cpu-0.package_power0", root.GetProperty("unique_id").GetString());
            Assert.Equal("cpt/florianmbp.local/cpu-0.package_power0/state", root.GetProperty("state_topic").GetString());
        }
    }

    [Fact]
    public void AddHomeAssistantDiscovery_Enabled_RegistersThePublisherAsHostedService()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMqttPublishing(CreateMqttOptions());
        services.AddHomeAssistantDiscovery(new AppOptions { Mqtt = CreateMqttOptions(), Collector = CreateCollectorOptions() });

        using var provider = services.BuildServiceProvider();

        var hosted = provider.GetServices<IHostedService>().ToList();
        var discovery = Assert.Single(hosted.OfType<HaDiscoveryPublisher>());

        // The very same instance serves as the singleton (one wiring, one drain loop).
        Assert.Same(discovery, provider.GetRequiredService<HaDiscoveryPublisher>());
    }

    [Fact]
    public void AddHomeAssistantDiscovery_DisabledPublishing_RegistersNothing()
    {
        // Discovery mirrors the publishing enablement (ticket #5: "for each published
        // sensor" — no separate flag): mqtt.enabled false → nothing registered, even
        // without AddMqttPublishing having run (the disabled path returns before the
        // ordering check).
        var services = new ServiceCollection();
        services.AddLogging();

        var options = CreateMqttOptions();
        options.Enabled = false;
        services.AddHomeAssistantDiscovery(new AppOptions { Mqtt = options, Collector = CreateCollectorOptions() });

        using var provider = services.BuildServiceProvider();
        Assert.Empty(provider.GetServices<IHostedService>());
        Assert.Empty(provider.GetServices<HaDiscoveryPublisher>());
    }

    [Fact]
    public void AddHomeAssistantDiscovery_WithoutMqttPublishing_Throws()
    {
        // Ordering contract (fail fast at registration): discovery rides the MQTT
        // publisher's seams — AddMqttPublishing must have run first.
        var services = new ServiceCollection();
        services.AddLogging();

        var exception = Assert.Throws<InvalidOperationException>(
            () => services.AddHomeAssistantDiscovery(new AppOptions { Mqtt = CreateMqttOptions(), Collector = CreateCollectorOptions() }));
        Assert.Contains("AddMqttPublishing", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AddHomeAssistantDiscovery_NullArguments_Throw()
    {
        // Fully qualified: Cpt.Mqtt has a ServiceCollectionExtensions too (AddMqttPublishing).
        Assert.Throws<ArgumentNullException>(
            () => Cpt.HomeAssistant.ServiceCollectionExtensions.AddHomeAssistantDiscovery(null!, new AppOptions()));
        Assert.Throws<ArgumentNullException>(
            () => new ServiceCollection().AddHomeAssistantDiscovery(null!));
    }
}