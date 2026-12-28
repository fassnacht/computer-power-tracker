using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.Mqtt;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cpt.HomeAssistant;

/// <summary>
/// The Home Assistant MQTT discovery publisher (ticket #5): keeps a RETAINED discovery
/// config for every published sensor
/// (<c>&lt;discovery_prefix&gt;/sensor/&lt;host&gt;/&lt;sensor-key&gt;/config</c> — the
/// host/key levels are sanitized to HA's discovery-topic character class, dots are
/// illegal there; see <see cref="HaDiscoveryConfigBuilder.DiscoveryTopic"/>), payload
/// per <see cref="HaDiscoveryConfigBuilder"/>) and RE-PUBLISHES ALL of them on every
/// successful (re)connect — the ticket's requirement, and the recovery path for configs
/// whose publish failed during a connection loss.
/// <para>
/// <b>Wiring (ticket #5 seams in <see cref="MqttPublisher"/>, no restructuring):</b> the
/// constructor registers a sensor-batch observer (learns the published sensor set from
/// the sampling stream) and a connected-handler (re-publish trigger). Both fire on the
/// publisher's threads; this class owns no broker connection of its own — configs are
/// published through the MQTT publisher's live connection
/// (<see cref="ConnectionPublishDelegate"/>), buffered in a small pending queue and
/// drained by this service's loop so the sampling thread and the connect path never wait
/// on broker I/O.
/// </para>
/// <para>
/// <b>Delivery semantics:</b> configs are always retained (HA needs them at the broker to
/// discover entities after an HA restart — independent of the <c>mqtt.retain</c> state
/// setting) and use the configured <c>mqtt.qos</c> (the delegate publishes with it). A
/// config for a sensor first seen while disconnected stays pending until the next connect
/// (which re-queues everything anyway); a failed publish during a connection loss stops
/// the drain — the next connect re-queues ALL configs, so nothing is lost.
/// </para>
/// <para>
/// <b>Lifecycle:</b> registered as a hosted service; the registration order in the host
/// matters — it must be registered AFTER <c>AddMqttPublishing</c> (its constructor needs
/// the publisher) and BEFORE the sampling worker (hosted services stop in reverse order:
/// sampling stops enqueuing first, then discovery, then the publisher winds down).
/// </para>
/// </summary>
public sealed class HaDiscoveryPublisher : BackgroundService
{
    /// <summary>
    /// The project name — used as the HA device manufacturer and the discovery origin
    /// name. Ticket #5 decision: an open-source telemetry collector identifies itself by
    /// its project name (no corporate manufacturer exists); the same string seeds the
    /// derived client id / device identifier base (<see cref="DeviceIdentity.BaseName"/>).
    /// </summary>
    internal const string ProjectName = "computer-power-tracker";

    /// <summary>
    /// expire_after derivation (ticket #5): ~3× the sampling interval (two missed cycles
    /// still count as available) with a 30 s floor — a 1 s-interval setup must not flap
    /// "unavailable" in HA on a single hiccup. HA marks the entity unavailable after this
    /// many seconds without a state update.
    /// </summary>
    internal const int ExpireAfterFloorSeconds = 30;
    private const int ExpireAfterIntervalFactor = 3;

    private readonly ILogger<HaDiscoveryPublisher> _logger;
    private readonly HaDiscoveryContext _context;
    private readonly string _discoveryPrefix;
    private readonly ConcurrentQueue<DiscoveryConfig> _pendingConfigs = new();
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
    private readonly Dictionary<string, HaDiscoverySensor> _sensors = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    // The publish delegate of the CURRENT connection — (re)set by the connected-handler
    // on every successful connect; null until the first connect. Only the drain-loop
    // thread reads it for publishing; the connect thread writes it.
    private volatile ConnectionPublishDelegate? _publish;

    // Drain-loop failure-log state (first failure of an episode: Warning, repeats: Debug —
    // the repo's state-change logging pattern). Only touched by the drain loop.
    private bool _publishFailureLogged;

    /// <summary>
    /// DI constructor: the machine hostname comes from <see cref="Dns.GetHostName"/> —
    /// the production identity seam (see <see cref="DeviceIdentity"/>).
    /// </summary>
    public HaDiscoveryPublisher(
        MqttPublisher mqttPublisher,
        MqttOptions mqttOptions,
        CollectorOptions collectorOptions,
        ILogger<HaDiscoveryPublisher> logger)
        : this(mqttPublisher, mqttOptions, collectorOptions, logger, Dns.GetHostName())
    {
    }

    /// <summary>
    /// Test seam: pins the machine hostname (mirrors <c>MqttPublisherTuning.HostName</c>)
    /// so discovery topics/identifiers stay deterministic in tests.
    /// </summary>
    internal HaDiscoveryPublisher(
        MqttPublisher mqttPublisher,
        MqttOptions mqttOptions,
        CollectorOptions collectorOptions,
        ILogger<HaDiscoveryPublisher> logger,
        string machineHostName)
    {
        ArgumentNullException.ThrowIfNull(mqttPublisher);
        ArgumentNullException.ThrowIfNull(mqttOptions);
        ArgumentNullException.ThrowIfNull(collectorOptions);
        ArgumentNullException.ThrowIfNull(logger);
        // An empty/whitespace hostname is an environment condition, NOT an error (review
        // M2): the identity seam degrades to the "unknown" host segment exactly like the
        // pre-#5 behavior, so startup must not fail on it. null stays a programming error.
        ArgumentNullException.ThrowIfNull(machineHostName);

        _logger = logger;

        // The topic/identity context — the SAME seams as the MQTT publisher: the host
        // segment and device identifier via DeviceIdentity (mqtt.device_name when set,
        // else the machine hostname), the topic prefix via MqttTopicLayout.Normalize.
        _context = new HaDiscoveryContext
        {
            HostSegment = DeviceIdentity.ResolveHostSegment(mqttOptions, machineHostName),
            DeviceIdentifier = DeviceIdentity.ResolveDeviceId(mqttOptions, machineHostName),
            DeviceName = DeviceIdentity.ResolveHostName(mqttOptions, machineHostName),
            Manufacturer = ProjectName,
            Model = DescribeModel(),
            SwVersion = ReadSwVersion(),
            OriginName = ProjectName,
            OriginSupportUrl = ReadRepositoryUrl(),
            TopicPrefix = MqttTopicLayout.NormalizeTopicPrefix(mqttOptions.TopicPrefix),
            ExpireAfterSeconds = ComputeExpireAfterSeconds(collectorOptions.IntervalSeconds),
        };
        _discoveryPrefix = HaDiscoveryConfigBuilder.NormalizeDiscoveryPrefix(mqttOptions.DiscoveryPrefix);

        // Seam wiring (ticket #5): the batch observer learns the published sensor set;
        // the connected-handler re-publishes every config on every (re)connect. Both are
        // attached at construction — the host constructs all hosted services before
        // starting any, so the subscriptions are in place before the first connect.
        mqttPublisher.AddSensorBatchObserver(TrackSensors);
        mqttPublisher.ConnectedAsync += OnConnectedAsync;
    }

    /// <summary>Test seam: the resolved discovery context (expire_after, device block, topics).</summary>
    internal HaDiscoveryContext Context => _context;

    /// <summary>Test seam: number of discovery configs queued for publishing.</summary>
    internal int PendingConfigCount => _pendingConfigs.Count;

    /// <summary>Test seam: snapshot of the queued discovery configs (topic + payload).</summary>
    internal IReadOnlyList<DiscoveryConfig> PendingConfigs => [.. _pendingConfigs];

    /// <summary>Test seam: the tracked sensor inputs (key → resolved inputs), snapshot.</summary>
    internal IReadOnlyDictionary<string, HaDiscoverySensor> TrackedSensors
    {
        get
        {
            lock (_gate)
            {
                return new Dictionary<string, HaDiscoverySensor>(_sensors, StringComparer.Ordinal);
            }
        }
    }

    /// <summary>
    /// Records one sampling cycle's sensor set and queues discovery configs for sensors
    /// seen for the first time (ticket #5). Invoked by the MQTT publisher's batch-observer
    /// seam — must stay fast and non-blocking (the sampling loop thread calls it):
    /// tracking is a dictionary update plus JSON build for NEW keys only; the actual
    /// publishing happens on the drain loop.
    /// <para>
    /// Phase 4 seam: today the resolved topic key + display name come straight from the
    /// sensor; the filter pipeline (ticket #6) will hand resolved overrides
    /// (<c>sensor_filters.overrides</c>: <c>topic_key</c>, <c>name</c>) through here.
    /// </para>
    /// <para>
    /// <b>Known limitation (accepted for ticket #5):</b> tracking only ADDS/UPDATES — a
    /// sensor that stops appearing (removed hardware, or a Phase 4 filter drop) keeps its
    /// tracked entry, so its config is re-queued on every reconnect and the retained
    /// config lives on as a ghost entity in HA. Removal (publishing an EMPTY payload on
    /// the config topic — HA's documented removal mechanism) is a Phase 4 concern
    /// (ticket #6), which owns the filter lifecycle.
    /// </para>
    /// </summary>
    public void TrackSensors(IReadOnlyList<HardwareSensor> sensors)
    {
        ArgumentNullException.ThrowIfNull(sensors);

        List<DiscoveryConfig>? freshConfigs = null;
        lock (_gate)
        {
            foreach (var sensor in sensors)
            {
                var input = new HaDiscoverySensor
                {
                    TopicKey = sensor.Key,
                    Name = sensor.Name,
                    Type = sensor.Type,
                };

                var isNew = !_sensors.ContainsKey(sensor.Key);
                _sensors[sensor.Key] = input; // keep the latest inputs for the re-publish on connect

                if (isNew)
                {
                    (freshConfigs ??= []).Add(BuildConfig(input));
                }
            }
        }

        if (freshConfigs is not null)
        {
            EnqueueConfigs(freshConfigs);
        }
    }

    /// <summary>
    /// Connected-handler (ticket #5): stores the live publish delegate and re-queues ALL
    /// tracked configs — the "re-publish on every (re)connect" requirement. Publishing
    /// happens on the drain loop, never inline in the connect path (a slow broker must
    /// not delay the state pump).
    /// </summary>
    private Task OnConnectedAsync(ConnectionPublishDelegate publish, CancellationToken cancellationToken)
    {
        _publish = publish;
        EnqueueConfigs(SnapshotConfigs());
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                // Wait for queued configs or shutdown. Configs queued before the first
                // connect stay pending until that connect re-queues them.
                await _signal.WaitAsync(stoppingToken).ConfigureAwait(false);

                var publish = _publish;
                if (publish is null)
                {
                    continue; // not connected yet — the pending configs wait for the first connect
                }

                while (_pendingConfigs.TryDequeue(out var config))
                {
                    try
                    {
                        await publish(config.Topic, Encoding.UTF8.GetBytes(config.Payload), retain: true, stoppingToken)
                            .ConfigureAwait(false);
                        _publishFailureLogged = false;
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        return; // shutdown — the drain loop ends with the host
                    }
                    catch (Exception ex)
                    {
                        // The connection dropped mid-drain (the delegate is only refreshed
                        // on the next connect): stop draining. The remaining configs stay
                        // queued and the next connect re-queues ALL of them — nothing is
                        // lost. State-change logging (Warning once per episode).
                        if (!_publishFailureLogged)
                        {
                            _publishFailureLogged = true;
                            _logger.LogWarning(
                                ex,
                                "Failed to publish a Home Assistant discovery config; the MQTT connection is " +
                                "likely down — configs are re-published on the next (re)connect.");
                        }
                        else
                        {
                            _logger.LogDebug(ex, "Failed to publish a Home Assistant discovery config.");
                        }

                        break; // outer loop: wait for the next connect (or shutdown)
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown — graceful (the retained configs already published live on at the
            // broker; a pending re-publish restarts with the next run).
        }
    }

    /// <summary>Builds the discovery config (topic + JSON payload) for one sensor input.</summary>
    private DiscoveryConfig BuildConfig(HaDiscoverySensor sensor) =>
        new(
            HaDiscoveryConfigBuilder.DiscoveryTopic(_discoveryPrefix, _context.HostSegment, sensor.TopicKey),
            HaDiscoveryConfigBuilder.Build(sensor, _context));

    /// <summary>Snapshot of the configs for ALL tracked sensors (the re-publish set).</summary>
    private List<DiscoveryConfig> SnapshotConfigs()
    {
        lock (_gate)
        {
            return [.. _sensors.Values.Select(BuildConfig)];
        }
    }

    private void EnqueueConfigs(IEnumerable<DiscoveryConfig> configs)
    {
        foreach (var config in configs)
        {
            _pendingConfigs.Enqueue(config);
        }

        // Wake one waiting drain iteration. Over-signalling is harmless: the loop
        // re-checks emptiness (TryDequeue) before it waits again (same pattern as the
        // MQTT state queue). The semaphore is intentionally not disposed: a TrackSensors
        // racing with shutdown must not crash the (already exiting) sampling path —
        // MqttPublisher's queue follows the same no-dispose pattern.
        _signal.Release();
    }

    /// <summary>
    /// Device model string: OS family + CPU architecture (e.g. "Linux X64",
    /// "Windows X64"). macOS lands with Phase 7 — until then other platforms report
    /// "Other" (the architecture is still meaningful).
    /// </summary>
    private static string DescribeModel()
    {
        var os = RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "Linux"
            : RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "Windows"
            : "Other";
        return os + " " + RuntimeInformation.OSArchitecture;
    }

    /// <summary>
    /// The application version for the device/origin <c>sw_version</c>: the assembly's
    /// informational version (SDK-generated from the <c>Version</c> property — includes
    /// the source revision when built inside a git repository). Fallback: "0.0.0".
    /// </summary>
    private static string ReadSwVersion()
    {
        var informationalVersion = typeof(HaDiscoveryPublisher).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return string.IsNullOrWhiteSpace(informationalVersion) ? "0.0.0" : informationalVersion;
    }

    /// <summary>
    /// The repository URL for the origin <c>support_url</c> (SDK-generated
    /// <see cref="AssemblyMetadataAttribute"/> from the build properties); <c>null</c>
    /// when the attribute is absent — the builder then omits the field.
    /// </summary>
    private static string? ReadRepositoryUrl() =>
        typeof(HaDiscoveryPublisher).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(metadata => string.Equals(metadata.Key, "RepositoryUrl", StringComparison.Ordinal))?.Value;

    /// <summary>
    /// expire_after = max(3 × sampling interval, <see cref="ExpireAfterFloorSeconds"/>) —
    /// see the constant's remarks. Computed in <see cref="long"/> and clamped: the config
    /// validates interval ≥ 1 but allows up to <see cref="int.MaxValue"/> (3× would
    /// overflow).
    /// </summary>
    internal static int ComputeExpireAfterSeconds(int intervalSeconds)
    {
        var expireAfter = (long)intervalSeconds * ExpireAfterIntervalFactor;
        expireAfter = Math.Max(expireAfter, ExpireAfterFloorSeconds);
        return (int)Math.Min(expireAfter, int.MaxValue);
    }

    /// <summary>One queued discovery config publication: topic + JSON payload.</summary>
    internal sealed record DiscoveryConfig(string Topic, string Payload);
}