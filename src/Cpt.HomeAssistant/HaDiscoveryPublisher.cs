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

    /// <summary>
    /// Consecutive absent cycles before a vanished sensor's discovery config is removed
    /// (ticket #6 ghost-entity removal). A sensor missing from ONE cycle is usually a
    /// transient glitch (the collectors skip unreadable/negative readings per cycle by
    /// design) — removing its HA entity on a single hiccup and re-adding it the next
    /// cycle would churn the entity registry (and lose its history) for nothing. Two
    /// consecutive absent cycles confirm the sensor is really gone (hardware removal,
    /// filter/toggle drop). The hand-off's literal wording ("sees keys that vanished")
    /// is implemented with this one-cycle debounce; see <see cref="TrackBatch"/>.
    /// Ticket #42: the cycles counted are COMPLETE cycles only — the counter is frozen
    /// while a collector failed (absence may be the outage, not vanished hardware).
    /// </summary>
    internal const int VanishRemovalGraceCycles = 2;

    private readonly ILogger<HaDiscoveryPublisher> _logger;
    private readonly HaDiscoveryContext _context;
    private readonly string _discoveryPrefix;
    private readonly ConcurrentQueue<DiscoveryConfig> _pendingConfigs = new();
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
    private readonly Dictionary<string, HaDiscoverySensor> _sensors = new(StringComparer.Ordinal);

    // Ticket #6 / R1: sensor keys whose resolved discovery inputs are malformed (blank
    // name/topic_key — reachable via YAML overrides) and already warned about: the
    // episode state of the per-sensor isolation (Warning on the first occurrence,
    // Debug on repeats; reset when the sensor is healthy again). Under _gate.
    private readonly HashSet<string> _malformedSensorKeys = new(StringComparer.Ordinal);

    // Ticket #6: consecutive absent cycles per tracked sensor (the vanish-removal
    // grace counter — see VanishRemovalGraceCycles). Ticket #42: only COMPLETE cycles
    // advance it — frozen while a collector failed (TrackBatch). Under _gate.
    private readonly Dictionary<string, int> _absentCycles = new(StringComparer.Ordinal);

    // Ticket #6 / R1: tracked keys whose config build failed during the reconnect
    // re-publish enumeration (SnapshotConfigs) and already warned about — the episode
    // state of that isolation (reset when the entry builds again). Under _gate.
    private readonly HashSet<string> _requeueMalformedKeys = new(StringComparer.Ordinal);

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
        // Ticket #42: the observer receives the full SensorBatch (sensors + failed-
        // collector names) — TrackBatch suppresses absence counting while a collector
        // failed, so a collector outage never removes the entities of its sensors.
        mqttPublisher.AddSensorBatchObserver(TrackBatch);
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
    /// Convenience overload (ticket #42): records one sampling cycle's sensor set as a
    /// batch collected WITHOUT collector failures — equivalent to
    /// <see cref="TrackBatch"/> with empty <see cref="SensorBatch.FailedCollectorNames"/>.
    /// See <see cref="TrackBatch"/> for the full contract.
    /// </summary>
    public void TrackSensors(IReadOnlyList<HardwareSensor> sensors)
    {
        ArgumentNullException.ThrowIfNull(sensors);
        TrackBatch(new SensorBatch(sensors, []));
    }

    /// <summary>
    /// Records one sampling cycle's sensor batch and queues discovery configs for sensors
    /// seen for the first time (ticket #5). Invoked by the MQTT publisher's batch-observer
    /// seam — must stay fast and non-blocking (the sampling loop thread calls it):
    /// tracking is a dictionary update plus JSON build for NEW keys only; the actual
    /// publishing happens on the drain loop. Ticket #42: the batch additionally carries
    /// the collection-completeness context (the names of the collectors that failed this
    /// cycle) — see the absence-counting paragraph below.
    /// <para>
    /// <b>Resolved overrides (ticket #6):</b> the filter pipeline runs BEFORE this seam —
    /// the batch carries the RESOLVED sensors (overrides folded in: <c>topic_key</c> →
    /// <see cref="HardwareSensor.Key"/>, <c>name</c> → <see cref="HardwareSensor.Name"/>,
    /// multiplier folded into the value), so the inputs stored here are already the
    /// resolved ones the config builder consumes.
    /// </para>
    /// <para>
    /// <b>Per-sensor isolation (ticket #6 / review R1):</b> one malformed sensor — a
    /// blank resolved name/topic_key (reachable via YAML overrides), or any future
    /// builder failure — is skipped for THAT sensor alone: Warning on the first
    /// occurrence of an episode, Debug on repeats (state-change pattern; the episode
    /// resets when the sensor is healthy again). A malformed sensor never discards the
    /// batch's configs and never poisons the reconnect re-queue (the lazy enumeration in
    /// <see cref="SnapshotConfigs"/> isolates per sensor as well). The resolved inputs
    /// are validated against the builder's fail-fast contract BEFORE storing; a sensor
    /// that turns malformed mid-run keeps its last-known-good tracked entry.
    /// </para>
    /// <para>
    /// <b>Ghost-entity removal (ticket #6):</b> tracked sensors that vanish from the
    /// batch (hardware removal, filter/toggle drop, collector degradation) are removed
    /// after <see cref="VanishRemovalGraceCycles"/> consecutive absent cycles: an EMPTY
    /// (retained) payload is published to the sensor's discovery config topic — Home
    /// Assistant's documented removal mechanism ("To remove the component, publish an
    /// empty string to the discovery topic",
    /// https://www.home-assistant.io/integrations/mqtt/) — and the sensor is dropped
    /// from tracking, so the reconnect re-queue cannot resurrect it. Removal and the
    /// re-publish-on-reconnect logic cannot fight: a removed sensor is gone from the
    /// tracked set the reconnect enumerates, and a vanished-then-restored sensor simply
    /// re-enters as new (within the grace window it never left).
    /// <b>Scope caveat (precise reason):</b> removal is per-run — the tracker starts
    /// empty on every run, so retained configs of a PREVIOUS run (e.g. a component
    /// toggled off before a restart) are not removed by this mechanism; cleaning those
    /// up would require cross-run state (a broker subscribe seam to enumerate retained
    /// configs, or local persistence — the latter conflicts with the project's
    /// no-local-persistence design). Mid-run vanish — the case this mechanism owns —
    /// is fully covered.
    /// </para>
    /// <para>
    /// <b>Collector failure vs. vanished sensor (ticket #42):</b> absence counting only
    /// advances on cycles where collection was COMPLETE (no collector failed). A sensor
    /// missing from an INCOMPLETE cycle is not counted toward removal at all — its
    /// absence may be the failing collector's outage, not vanished hardware (transient
    /// sysfs permission problem, tool unavailable, monitor hiccup). The counters are
    /// FROZEN while a collector failed (no increments, no removals — presence still
    /// resets counters for sensors that ARE in the batch) and counting resumes on the
    /// next complete cycle: a genuinely vanished sensor is removed once its complete
    /// absent cycles reach the grace threshold — the freeze RETAINS pre-outage
    /// progress, so absences counted BEFORE the outage still count toward the
    /// post-recovery removal (it can land after fewer than
    /// <see cref="VanishRemovalGraceCycles"/> complete absent cycles post-recovery).
    /// Rationale: a whole-collector failure
    /// persisting ≥ 2 cycles would otherwise remove every entity of that collector —
    /// destroying HA history — even though the per-cycle Warning (the sampling loop's
    /// collector-failure warning) already signals a data-source outage rather than
    /// vanished hardware. Suppression is global per cycle (the batch carries collector
    /// NAMES, not per-sensor provenance, so absence cannot be attributed to a specific
    /// collector): while ANY collector failed, no sensor's absence counts. The most
    /// conservative reading of the issue's direction ("absence counting can be
    /// suppressed ... while a collector is failing"): an entity outlives its grace
    /// window at worst; history is never destroyed by an outage. The suppression is
    /// Debug-logged when it actually holds an absence back (the outage itself is
    /// already warned about every cycle by the sampling loop).
    /// </para>
    /// </summary>
    public void TrackBatch(SensorBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(batch.Sensors);

        var sensors = batch.Sensors;
        List<DiscoveryConfig>? freshConfigs = null;
        List<DiscoveryConfig>? removalConfigs = null;
        List<(string Key, Exception Error)>? malformedWarnings = null;
        List<(string Key, Exception Error)>? malformedDebugs = null;
        var present = new HashSet<string>(StringComparer.Ordinal);

        // Ticket #42: absences the frozen counters held back this cycle (incomplete
        // collection only) — decided under the gate, logged after it.
        var suppressedAbsences = 0;

        lock (_gate)
        {
            foreach (var sensor in sensors)
            {
                // Present in the batch — even if malformed (skipped below): a transiently
                // broken reading must not count toward removal of its config.
                present.Add(sensor.Key);

                try
                {
                    var input = new HaDiscoverySensor
                    {
                        TopicKey = sensor.Key,
                        Name = sensor.Name,
                        Type = sensor.Type,
                        Kind = sensor.Kind, // ticket #88: the origin taxonomy rides the discovery config's `kind` attribute
                    };

                    // R1 layer 1 (ticket #6): validate against the builder's fail-fast
                    // contract BEFORE storing — a blank resolved name/topic_key would
                    // create a nameless entity / an empty topic level, and HA's failure
                    // mode on a broken config is silent.
                    ValidateResolvedInputs(input);

                    bool isNew = !_sensors.ContainsKey(sensor.Key);
                    DiscoveryConfig? config = isNew ? BuildConfig(input) : null; // build BEFORE storing: a throwing build must not leave a tracked-but-configless entry

                    _absentCycles.Remove(sensor.Key);
                    _malformedSensorKeys.Remove(sensor.Key); // healthy: reset the R1 episode
                    _sensors[sensor.Key] = input;            // keep the latest inputs for the reconnect re-publish

                    if (config is not null)
                    {
                        (freshConfigs ??= []).Add(config);
                    }
                }
                catch (Exception ex)
                {
                    // R1 (ticket #6): per-sensor isolation — skip JUST this sensor.
                    // Episode state under the gate; logging happens after the lock.
                    if (_malformedSensorKeys.Add(sensor.Key))
                    {
                        (malformedWarnings ??= []).Add((sensor.Key, ex));
                    }
                    else
                    {
                        (malformedDebugs ??= []).Add((sensor.Key, ex));
                    }
                }
            }

            // Ghost-entity removal (ticket #6): tracked sensors missing from this batch.
            // Absence counting (grace) happens under the gate; the removal publications
            // are queued like any other config (the drain loop publishes them retained).
            // Ticket #42: absence counting only advances on COMPLETE cycles — while a
            // collector failed, the counters are frozen (see the TrackBatch remarks): a
            // sensor missing from an incomplete cycle may belong to the failing collector
            // rather than being genuinely gone.
            List<string>? vanished = null;
            if (batch.IsCollectionComplete)
            {
                foreach (var key in _sensors.Keys)
                {
                    if (present.Contains(key))
                    {
                        continue;
                    }

                    var absentCycles = _absentCycles.GetValueOrDefault(key) + 1;
                    if (absentCycles < VanishRemovalGraceCycles)
                    {
                        _absentCycles[key] = absentCycles;
                        continue;
                    }

                    (vanished ??= []).Add(key);
                }
            }
            else
            {
                // Suppressed cycle: count how many absences the freeze held back (for the
                // Debug trace below) — nothing is incremented, nothing is removed.
                foreach (var key in _sensors.Keys)
                {
                    if (!present.Contains(key))
                    {
                        suppressedAbsences++;
                    }
                }
            }

            if (vanished is not null)
            {
                foreach (var key in vanished)
                {
                    var input = _sensors[key];
                    _sensors.Remove(key);
                    _absentCycles.Remove(key);
                    _malformedSensorKeys.Remove(key);
                    _requeueMalformedKeys.Remove(key); // review N1: episode-state symmetry

                    (removalConfigs ??= []).Add(new DiscoveryConfig(
                        HaDiscoveryConfigBuilder.DiscoveryTopic(_discoveryPrefix, _context.HostSegment, input.TopicKey),
                        string.Empty)); // HA's documented removal mechanism: empty (retained) payload
                }
            }
        }

        if (freshConfigs is not null)
        {
            EnqueueConfigs(freshConfigs);
        }

        if (removalConfigs is not null)
        {
            EnqueueConfigs(removalConfigs);
        }

        // Malformed-sensor logging OUTSIDE the gate (the episode state was decided under
        // it): Warning on the first occurrence of an episode, Debug on repeats.
        if (malformedWarnings is not null)
        {
            foreach (var (key, error) in malformedWarnings)
            {
                _logger.LogWarning(
                    error,
                    "Home Assistant discovery: skipping sensor '{Key}' — its resolved discovery inputs are " +
                    "malformed (blank name or topic key); it is not tracked and no config is published for it " +
                    "until it is healthy again.",
                    key);
            }
        }

        if (malformedDebugs is not null)
        {
            foreach (var (key, error) in malformedDebugs)
            {
                _logger.LogDebug(
                    error,
                    "Home Assistant discovery: skipping sensor '{Key}' (malformed resolved inputs; episode ongoing).",
                    key);
            }
        }

        // Ticket #42: trace the suppression when it actually held an absence back (the
        // outage itself is already warned about EVERY cycle by the sampling loop — this
        // layer stays at Debug so a failing collector never doubles the log volume;
        // repeat cycles stay at Debug like the repo's state-change patterns).
        if (suppressedAbsences > 0)
        {
            _logger.LogDebug(
                "Home Assistant discovery: sensor-absence counting is suppressed this cycle — " +
                "collector(s) [{FailedCollectors}] failed; {Count} tracked sensor absence(s) not counted. " +
                "Discovery entities are only removed on cycles where collection was complete.",
                string.Join(", ", batch.FailedCollectorNames),
                suppressedAbsences);
        }
    }

    /// <summary>
    /// R1 layer 1 (ticket #6): the builder's fail-fast contract, checked before storing —
    /// mirrors <see cref="HaDiscoveryConfigBuilder.Build"/>'s guards exactly (a blank
    /// resolved name would create a nameless HA entity; a blank topic key an empty topic
    /// level). Kept in sync by the per-sensor isolation tests.
    /// </summary>
    private static void ValidateResolvedInputs(HaDiscoverySensor input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.TopicKey);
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

    /// <summary>
    /// Snapshot of the configs for ALL tracked sensors (the re-publish set). R1 layer 2
    /// (ticket #6): per-sensor isolation in the enumeration path — a single failing entry
    /// is skipped (Warning on the first occurrence of an episode, silent repeats) and
    /// never poisons the re-publish of the remaining configs. Entries are validated
    /// before storing (see <see cref="TrackBatch"/>), so this is defense in depth
    /// against future builder failures.
    /// </summary>
    private List<DiscoveryConfig> SnapshotConfigs()
    {
        List<DiscoveryConfig>? configs = null;
        List<(string Key, Exception Error)>? warnings = null;

        lock (_gate)
        {
            foreach (var (key, input) in _sensors)
            {
                try
                {
                    (configs ??= []).Add(BuildConfig(input));
                    _requeueMalformedKeys.Remove(key); // builds again: reset the episode
                }
                catch (Exception ex)
                {
                    if (_requeueMalformedKeys.Add(key))
                    {
                        (warnings ??= []).Add((key, ex));
                    }
                }
            }
        }

        if (warnings is not null)
        {
            foreach (var (key, error) in warnings)
            {
                _logger.LogWarning(
                    error,
                    "Home Assistant discovery: skipping sensor '{Key}' in the reconnect re-publish — building its " +
                    "config failed; the remaining tracked configs are re-published.",
                    key);
            }
        }

        return configs ?? [];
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