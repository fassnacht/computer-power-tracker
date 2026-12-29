using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Protocol;

namespace Cpt.Mqtt;

/// <summary>
/// Publishes one message on the publisher's current broker connection with the configured
/// QoS (ticket #5 seam — see <see cref="MqttPublisher.ConnectedAsync"/>). Failures surface
/// as exceptions; connected-handlers are expected to absorb them or let the publisher's
/// connect loop do so (it logs and continues).
/// </summary>
/// <param name="topic">The full MQTT topic.</param>
/// <param name="payload">The UTF-8 payload bytes.</param>
/// <param name="retain">The retain flag (Home Assistant discovery configs: always true).</param>
/// <param name="cancellationToken">The publisher's lifetime token.</param>
public delegate Task ConnectionPublishDelegate(string topic, byte[] payload, bool retain, CancellationToken cancellationToken);

/// <summary>
/// The MQTT publishing layer (ticket #4): a hosted service that keeps a connection to the
/// configured broker, publishes each sampling cycle's sensor states to
/// <c>&lt;topic_prefix&gt;/&lt;host&gt;/&lt;sensor-key&gt;/state</c> and maintains the
/// availability topic <c>&lt;topic_prefix&gt;/&lt;host&gt;/availability</c>.
/// <para>
/// <b>Availability / LWT:</b> the client is configured with a last will and testament —
/// <c>offline</c> (retained) on the availability topic, published by the broker when this
/// client disconnects <i>unexpectedly</i> (crash, network loss, broker-side disconnect).
/// On every successful connect (and reconnect) the publisher announces <c>online</c>
/// (retained). On graceful shutdown it explicitly publishes <c>offline</c> and disconnects
/// with MQTT reason <c>NormalDisconnection</c>, so the LWT never fires for a planned stop —
/// the will is exclusively the signal for unplanned outages.
/// </para>
/// <para>
/// <b>Reconnect:</b> connection attempts retry with exponential backoff + jitter capped at
/// <see cref="ReconnectBackoff.MaxDelay"/> (parameters injectable via
/// <see cref="MqttPublisherTuning"/>; reset after every successful connect). Failure logging
/// is state-change based: the first failure of an outage episode is a Warning, repeats stay
/// at Debug, recovery is an Information — a dead broker must not spam the log.
/// </para>
/// <para>
/// <b>Offline buffering:</b> states enqueued while disconnected accumulate in a bounded
/// drop-oldest queue (<see cref="BoundedSensorStateQueue"/>) and are flushed as soon as the
/// connection is re-established. The sampling loop's <see cref="Enqueue"/> never blocks.
/// </para>
/// <para>
/// <b>Security:</b> credentials (<c>mqtt.user</c>/<c>mqtt.password</c>) are only handed to
/// the MQTT client options — they are never logged, and no log template renders the options
/// object or a connection string. TLS broker validation uses the OS trust store by default;
/// <c>mqtt.ca_certificate</c> (ticket #33) sets an explicit CA trust anchor (PEM file) for
/// self-signed / private-CA brokers — it REPLACES OS validation for the connection (the
/// file's certificate becomes the sole trust anchor) — and startup fails fast when the file
/// is missing, unreadable or invalid. Trust is re-decided in managed code against that anchor
/// (see <see cref="ValidateTlsAgainstCaAnchor"/>) — every handshake, error-free ones included:
/// the TLS stack's own validation may not consult custom trust stores (Windows/Schannel,
/// dotnet/runtime#139479), and an OS-trusted certificate must not slip through an anchor that
/// rejects it.
/// </para>
/// <para>
/// <b>Client id (ticket #33):</b> an empty <c>mqtt.client_id</c> derives a per-device
/// default (<c>computer-power-tracker-&lt;sanitized device identity&gt;</c>, where the
/// identity is <c>mqtt.device_name</c> when set, else the machine hostname — the same
/// seam as the topic host segment), so two machines sharing one broker never take over
/// each other's sessions with an identical static id. The derivation lives in
/// <see cref="DeviceIdentity"/> — the shared seam with the Home Assistant discovery layer
/// (ticket #5), whose device identifier derives from the same value.
/// </para>
/// <para>
/// <b>Downstream seams (ticket #5):</b> the publisher stays transport-generic; the Home
/// Assistant discovery layer (Cpt.HomeAssistant) hooks into it through two minimal seams
/// instead of restructuring it: <see cref="AddSensorBatchObserver"/> (a callback per
/// sensor batch handed to <see cref="Enqueue"/> — ticket #42: the callback receives the
/// full <see cref="SensorBatch"/> with the failed-collector names, not just the sensor
/// list) and <see cref="ConnectedAsync"/> (raised after every successful connect/reconnect,
/// carrying a <see cref="ConnectionPublishDelegate"/> for the live connection). Observer
/// and handler failures are absorbed (Debug-logged) — downstream layers must never break
/// the publish loop.
/// </para>
/// </summary>
public sealed class MqttPublisher : BackgroundService, ISensorPublisher
{
    private readonly ILogger<MqttPublisher> _logger;
    private readonly MqttPublisherTuning _tuning;
    private readonly Func<IMqttClient> _clientFactory;
    private readonly ReconnectBackoff _backoff;
    private readonly BoundedSensorStateQueue _queue;
    private readonly MqttClientOptions _clientOptions;
    private readonly MqttClientDisconnectOptions _gracefulDisconnectOptions;
    private readonly string _host;
    private readonly int _port;
    private readonly string _clientId;
    private readonly string _topicPrefix;
    private readonly string _hostSegment;
    private readonly string _availabilityTopic;
    private readonly MqttQualityOfServiceLevel _qos;
    private readonly bool _retain;

    // Ticket #5 downstream seams. Observers are added at host startup (before the first
    // Enqueue); the gate makes add/raise race-free regardless. The live client is set
    // when ExecuteAsync creates it — connection-scoped publishers (the ConnectedAsync
    // handlers) publish through it; only the ExecuteAsync thread touches it.
    // Ticket #42: observers receive the SensorBatch (sensors + failed-collector names),
    // not the bare sensor list — absence-driven consumers need the completeness context.
    private readonly List<Action<SensorBatch>> _batchObservers = [];
    private readonly Lock _observerGate = new();
    private IMqttClient? _client;

    // Connection-lifecycle state — only touched by the ExecuteAsync thread (plus the
    // DisconnectedAsync wake hook, which only touches the queue's semaphore).
    private bool _wasConnected;
    private bool _connectFailureLogged;
    private bool _publishFailureLogged;
    private int _overflowLogged;

    /// <summary>
    /// DI constructor: everything derives from the <c>mqtt</c> config section; production
    /// tuning defaults apply (see <see cref="MqttPublisherTuning.Default"/>), with the
    /// device identity resolved by <see cref="DeviceIdentity.ResolveHostName"/> (ticket
    /// #33/#5: <c>mqtt.device_name</c> when set, else the machine hostname — the shared
    /// identity seam with the Home Assistant discovery layer).
    /// </summary>
    public MqttPublisher(MqttOptions options, ILogger<MqttPublisher> logger)
        : this(options, logger, MqttPublisherTuning.Default with { HostName = DeviceIdentity.ResolveHostName(options, Dns.GetHostName()) })
    {
    }

    /// <summary>
    /// Test seam: explicit tuning (short delays/queues) and MQTT client factory.
    /// </summary>
    internal MqttPublisher(
        MqttOptions options,
        ILogger<MqttPublisher> logger,
        MqttPublisherTuning tuning,
        Func<IMqttClient>? clientFactory = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(tuning);

        _logger = logger;
        _tuning = tuning;
        _clientFactory = clientFactory ?? (() => new MqttClientFactory().CreateMqttClient());

        _host = options.Host;
        _port = options.Port;
        _topicPrefix = MqttTopicLayout.NormalizeTopicPrefix(options.TopicPrefix);
        _hostSegment = MqttTopicLayout.SanitizeHostSegment(tuning.HostName);
        // Client id (ticket #33): a configured value wins (trimmed); empty/whitespace →
        // derive the per-device default from the SAME device-identity seam as the topic
        // host segment (mqtt.device_name when set, else the machine hostname — pinned via
        // tuning in tests), so two machines sharing one broker never collide on the id.
        // The base name is shared with the HA device identifier (DeviceIdentity, ticket #5).
        _clientId = string.IsNullOrWhiteSpace(options.ClientId)
            ? DeviceIdentity.BaseName + "-" + _hostSegment
            : options.ClientId.Trim();
        _availabilityTopic = MqttTopicLayout.AvailabilityTopic(_topicPrefix, _hostSegment);
        _qos = MapQos(options.Qos);
        _retain = options.Retain;

        _backoff = tuning.Backoff;
        _queue = new BoundedSensorStateQueue(tuning.QueueCapacity);
        _clientOptions = BuildClientOptions(options, _clientId, _availabilityTopic, _qos, tuning, _logger);
        _gracefulDisconnectOptions = new MqttClientFactory()
            .CreateClientDisconnectOptionsBuilder()
            .WithReason(MqttClientDisconnectOptionsReason.NormalDisconnection)
            .Build();
    }

    /// <inheritdoc />
    public bool IsEnabled => true; // the real publisher is only registered when MQTT is configured

    /// <summary>
    /// The MQTT client options built from the config (LWT, TLS, credentials, topics).
    /// Test seam: unit tests assert the LWT/availability registration here instead of
    /// requiring a broker round-trip.
    /// </summary>
    internal MqttClientOptions ClientOptions => _clientOptions;

    /// <summary>Test seam: the availability topic (exposed for assertions, read-only).</summary>
    internal string AvailabilityTopic => _availabilityTopic;

    /// <summary>Test seam: the bounded state queue (exposed for offline-behavior assertions).</summary>
    internal BoundedSensorStateQueue StateQueue => _queue;

    /// <summary>
    /// Raised after every successful connect AND reconnect — after the availability
    /// announcement (ticket #5 seam). Handlers receive a <see cref="ConnectionPublishDelegate"/>
    /// for the live broker connection (configured QoS) and the publisher's lifetime token.
    /// Used by the Home Assistant discovery layer to re-publish its retained configs on
    /// every connection. Handlers are awaited INLINE on the connect path — like the
    /// batch observers they must stay fast and must not block the connect loop (the
    /// discovery layer buffers its publishing on its own drain loop for exactly this
    /// reason). Handler failures are absorbed (Debug-logged): a broken downstream
    /// layer must never break the publish loop — shutdown cancellation propagates to the
    /// connect loop as a normal exit.
    /// </summary>
    public event Func<ConnectionPublishDelegate, CancellationToken, Task>? ConnectedAsync;

    /// <summary>
    /// Registers an observer invoked with every sensor batch handed to <see cref="Enqueue"/>
    /// (after the states are buffered; ticket #5 seam). Ticket #42: the observer receives
    /// the full <see cref="SensorBatch"/> — the cycle's sensors PLUS the names of the
    /// collectors that failed this cycle — so absence-driven consumers (Home Assistant
    /// discovery) can distinguish collector failure from vanished sensors and suppress
    /// their absence counting while a collector is failing. Add observers at host startup
    /// (before the first enqueue); observer exceptions are absorbed (Debug-logged) so a
    /// broken observer never breaks publishing.
    /// </summary>
    public void AddSensorBatchObserver(Action<SensorBatch> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);

        lock (_observerGate)
        {
            _batchObservers.Add(observer);
        }
    }

    /// <inheritdoc />
    public void Enqueue(IReadOnlyList<HardwareSensor> sensors)
    {
        ArgumentNullException.ThrowIfNull(sensors);

        // Convenience overload (ticket #42): a batch collected WITHOUT collector failures —
        // the sampling loop uses the SensorBatch overload (it knows the failures).
        Enqueue(new SensorBatch(sensors, []));
    }

    /// <inheritdoc />
    public void Enqueue(SensorBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(batch.Sensors);

        var sensors = batch.Sensors;
        var timestamp = DateTimeOffset.UtcNow;
        var droppedBefore = _queue.DroppedCount;
        foreach (var sensor in sensors)
        {
            _queue.Enqueue(new SensorStateMessage(
                MqttTopicLayout.StateTopic(_topicPrefix, _hostSegment, sensor.Key),
                SensorStatePayload.Build(sensor, timestamp)));
        }

        // Overflow warning once per episode (reset when the queue drains below capacity):
        // a persistently offline publisher must not log every dropped state.
        if (_queue.DroppedCount > droppedBefore && Interlocked.Exchange(ref _overflowLogged, 1) == 0)
        {
            _logger.LogWarning(
                "The MQTT state queue is full ({Capacity} states); dropping the oldest buffered states. " +
                "Buffered states are flushed once the connection is re-established.",
                _queue.Capacity);
        }

        // Ticket #5 seam: hand the batch to the registered observers (e.g. Home Assistant
        // discovery tracking). Ticket #42: the batch carries the collection-completeness
        // context (failed-collector names) with it. Runs on the sampling loop thread —
        // observers must stay fast and non-blocking; their failures are absorbed below.
        RaiseSensorsEnqueued(batch);
    }

    /// <summary>
    /// Invokes every registered batch observer, absorbing failures (Debug-logged): the
    /// observers are a downstream convenience (ticket #5), never a publishing dependency.
    /// </summary>
    private void RaiseSensorsEnqueued(SensorBatch batch)
    {
        Action<SensorBatch>[] observers;
        lock (_observerGate)
        {
            observers = [.. _batchObservers];
        }

        foreach (var observer in observers)
        {
            try
            {
                observer(batch);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "A sensor batch observer failed; publishing continues.");
            }
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var client = _clientFactory();
        _client = client; // live-client reference for the ConnectedAsync seam (ticket #5)
        client.DisconnectedAsync += OnClientDisconnectedAsync;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                if (await TryConnectAsync(client, stoppingToken).ConfigureAwait(false))
                {
                    // Connected ('online' announced): pump states until the connection drops
                    // or shutdown is requested.
                    await PumpAsync(client, stoppingToken).ConfigureAwait(false);
                    if (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }

                    // Connection lost mid-pump: loop around and reconnect. The backoff was
                    // reset on the successful connect, so the first retry waits InitialDelay.
                    continue;
                }

                // Connect failed (logged state-change based inside TryConnectAsync): wait out
                // the backoff, then retry. States enqueued meanwhile buffer in the queue.
                var delay = _backoff.GetNextDelay();
                try
                {
                    await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break; // shutdown during the backoff wait
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown landed mid-connect (or mid-pump): not a failure — the graceful
            // shutdown below still announces 'offline' and disconnects cleanly. Keep the
            // execute task successful so the host exits with code 0 (same pattern as
            // SamplingWorker).
        }
        finally
        {
            await ShutdownAsync(client).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// One connect attempt. On success: resets the backoff and the failure-log state,
    /// announces <c>online</c> (retained) and logs the transition at Information (first
    /// connect vs. reconnect). On failure: logs the FIRST failure of an outage episode at
    /// Warning (repeats at Debug), returns <c>false</c>. Cancellation of
    /// <paramref name="stoppingToken"/> propagates (shutdown is not a connection failure).
    /// </summary>
    private async Task<bool> TryConnectAsync(IMqttClient client, CancellationToken stoppingToken)
    {
        try
        {
            var result = await client.ConnectAsync(_clientOptions, stoppingToken).ConfigureAwait(false);
            if (result.ResultCode != MqttClientConnectResultCode.Success)
            {
                // ConnectAsync normally throws on failure; treat an unexpected non-success
                // code as a failed attempt too (defensive).
                throw new MQTTnet.Exceptions.MqttCommunicationException(
                    $"The broker rejected the connection: {result.ResultCode} {result.ReasonString}".Trim());
            }

            _backoff.Reset();
            _connectFailureLogged = false;
            _publishFailureLogged = false;

            if (!_wasConnected)
            {
                _wasConnected = true;
                _logger.LogInformation(
                    "Connected to the MQTT broker {Host}:{Port} (client id '{ClientId}'); " +
                    "announced availability '{Online}' on {AvailabilityTopic}.",
                    _host,
                    _port,
                    _clientId,
                    MqttTopicLayout.OnlinePayload,
                    _availabilityTopic);
            }
            else
            {
                // Recovery after a drop episode is an Information too (the class contract:
                // failure Warning → repeats Debug → recovery Information) — episodes ≥ 2
                // must not be silent.
                _logger.LogInformation(
                    "Reconnected to the MQTT broker {Host}:{Port}; flushing buffered sensor states.",
                    _host,
                    _port);
            }

            await AnnounceAvailabilityAsync(client, MqttTopicLayout.OnlinePayload, stoppingToken).ConfigureAwait(false);

            // Ticket #5 seam: every successful connect AND reconnect hands the live
            // connection to the connected-handlers (Home Assistant discovery re-publishes
            // its retained configs here). Handler failures are absorbed — the publish
            // loop must not depend on any downstream layer.
            await RaiseConnectedAsync(PublishOnConnectionAsync, stoppingToken).ConfigureAwait(false);

            return true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw; // shutdown — handled by ExecuteAsync's finally
        }
        catch (Exception ex)
        {
            if (_connectFailureLogged)
            {
                _logger.LogDebug(ex, "MQTT connect attempt to {Host}:{Port} failed; retrying with backoff.", _host, _port);
            }
            else
            {
                _connectFailureLogged = true;
                _logger.LogWarning(
                    ex,
                    "MQTT connect to {Host}:{Port} failed; retrying with exponential backoff (capped at {MaxDelay}). " +
                    "Sensor states buffer in a bounded queue while offline.",
                    _host,
                    _port,
                    _tuning.Backoff.MaxDelay);
            }

            return false;
        }
    }

    /// <summary>
    /// Connected phase: publishes queued states (this is also the reconnect flush) until
    /// the connection drops or shutdown is requested, then returns.
    /// </summary>
    private async Task PumpAsync(IMqttClient client, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested && client.IsConnected)
        {
            while (client.IsConnected && _queue.TryDequeue(out var state))
            {
                if (!await PublishStateAsync(client, state, stoppingToken).ConfigureAwait(false))
                {
                    return; // connection lost (or shutdown): the outer loop reconnects/exits
                }
            }

            if (_queue.Count < _queue.Capacity)
            {
                // Queue drained below capacity: allow a fresh overflow warning later.
                Interlocked.Exchange(ref _overflowLogged, 0);
            }

            if (stoppingToken.IsCancellationRequested || !client.IsConnected)
            {
                return;
            }

            // Idle: wait for a new state (signalled by Enqueue) or a disconnect wake. The
            // poll interval is only a safety net for missed signals.
            try
            {
                await _queue.WaitForSignalAsync(_tuning.IdlePollInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return; // shutdown
            }
        }
    }

    /// <summary>
    /// Publishes one buffered state with the configured QoS/retain. Returns <c>false</c>
    /// when the connection is gone (or shutdown was requested) so the pump exits.
    /// Failure logging is state-change based (Warning on the first failure of an episode).
    /// </summary>
    private async Task<bool> PublishStateAsync(IMqttClient client, SensorStateMessage state, CancellationToken stoppingToken)
    {
        try
        {
            var message = new MqttApplicationMessageBuilder()
                .WithTopic(state.Topic)
                .WithPayload(state.Payload)
                .WithRetainFlag(_retain)
                .WithQualityOfServiceLevel(_qos)
                .Build();

            var result = await client.PublishAsync(message, stoppingToken).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                // The broker rejected the publish (e.g. unsupported QoS) but the connection
                // is fine: log and keep the loop running.
                _logger.LogDebug(
                    "Publishing to {Topic} was not accepted by the broker ({Reason}).",
                    state.Topic,
                    result.ReasonString);
                return true;
            }

            _publishFailureLogged = false;
            return true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return false; // shutdown: pump exits, graceful shutdown runs
        }
        catch (Exception ex)
        {
            if (_publishFailureLogged)
            {
                _logger.LogDebug(ex, "Publishing to {Topic} failed; the connection is down, reconnecting.", state.Topic);
            }
            else
            {
                _publishFailureLogged = true;
                _logger.LogWarning(
                    ex,
                    "Lost the MQTT connection while publishing to {Topic}; that state is dropped " +
                    "(the broker does not retry it). Remaining buffered states are kept and " +
                    "flushed after reconnecting.",
                    state.Topic);
            }

            return false;
        }
    }

    /// <summary>
    /// Best-effort availability announcement (<c>online</c>/<c>offline</c>), always retained
    /// so late subscribers (e.g. Home Assistant) learn the current state immediately.
    /// Never throws: a failed announcement must not break the publish loop.
    /// </summary>
    private async Task AnnounceAvailabilityAsync(IMqttClient client, string payload, CancellationToken cancellationToken)
    {
        try
        {
            var message = new MqttApplicationMessageBuilder()
                .WithTopic(_availabilityTopic)
                .WithPayload(payload)
                .WithRetainFlag(true)
                .WithQualityOfServiceLevel(_qos)
                .Build();

            var result = await client.PublishAsync(message, cancellationToken).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                _logger.LogDebug(
                    "Availability announcement '{Payload}' was not accepted by the broker ({Reason}).",
                    payload,
                    result.ReasonString);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to announce availability '{Payload}' on {Topic}.", payload, _availabilityTopic);
        }
    }

    /// <summary>
    /// Invokes every <see cref="ConnectedAsync"/> handler with the live-connection publish
    /// delegate (ticket #5 seam). Failures are absorbed per handler (Debug-logged) so one
    /// broken downstream layer cannot break the connect loop; shutdown cancellation
    /// propagates (the connect loop treats it as a normal exit).
    /// </summary>
    private async Task RaiseConnectedAsync(ConnectionPublishDelegate publish, CancellationToken stoppingToken)
    {
        var handlers = ConnectedAsync;
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                await ((Func<ConnectionPublishDelegate, CancellationToken, Task>)handler)(publish, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Shutdown landed mid-handler: not a failure.
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "A connected-handler failed; the publish loop continues.");
            }
        }
    }

    /// <summary>
    /// The <see cref="ConnectionPublishDelegate"/> handed to connected-handlers (ticket
    /// #5): publishes one message on the publisher's CURRENT broker connection with the
    /// configured QoS. The client reference is only valid while the publisher runs —
    /// handlers publish best-effort and absorb failures (the discovery layer re-publishes
    /// on the next connect anyway).
    /// </summary>
    private async Task PublishOnConnectionAsync(string topic, byte[] payload, bool retain, CancellationToken cancellationToken)
    {
        var client = _client;
        if (client is null || !client.IsConnected)
        {
            throw new InvalidOperationException("The MQTT publisher is not connected — the message was not published.");
        }

        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithRetainFlag(retain)
            .WithQualityOfServiceLevel(_qos)
            .Build();

        var result = await client.PublishAsync(message, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            // The broker rejected the publish (e.g. unsupported QoS): surface it so the
            // caller's failure logging sees it (a silent drop would hide the reason).
            throw new InvalidOperationException(
                $"Publishing to '{topic}' was not accepted by the broker ({result.ReasonString}).");
        }
    }

    /// <summary>
    /// Graceful shutdown (ticket #4 design): flush buffered states, announce <c>offline</c>
    /// explicitly and disconnect cleanly (MQTT reason <c>NormalDisconnection</c>) so the
    /// broker does NOT fire the last will for a planned stop — the LWT remains the signal
    /// for unexpected disconnects only. The host lifetime token is already cancelled here,
    /// so the shutdown work runs on a dedicated short time budget (best effort: a stuck
    /// broker must never block process exit).
    /// </summary>
    private async Task ShutdownAsync(IMqttClient client)
    {
        using var shutdownCts = new CancellationTokenSource(_tuning.ShutdownTimeout);
        var shutdownToken = shutdownCts.Token;

        try
        {
            if (!client.IsConnected)
            {
                if (_queue.Count > 0)
                {
                    _logger.LogDebug(
                        "Not connected at shutdown; dropping {Count} buffered sensor state(s). " +
                        "The broker publishes the last will ('offline') for the unexpected disconnect.",
                        _queue.Count);
                }
                else
                {
                    _logger.LogDebug(
                        "Not connected to the MQTT broker at shutdown; nothing to announce " +
                        "(the broker publishes the last will for unexpected disconnects).");
                }

                return;
            }

            // Graceful drain: publish whatever is still buffered before announcing offline.
            while (_queue.TryDequeue(out var state))
            {
                await PublishQuietlyAsync(client, state, shutdownToken).ConfigureAwait(false);
            }

            await AnnounceAvailabilityAsync(client, MqttTopicLayout.OfflinePayload, shutdownToken).ConfigureAwait(false);
            await client.DisconnectAsync(_gracefulDisconnectOptions, shutdownToken).ConfigureAwait(false);
            _logger.LogInformation(
                "Disconnected from the MQTT broker; announced availability '{Offline}' on {AvailabilityTopic}.",
                MqttTopicLayout.OfflinePayload,
                _availabilityTopic);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Graceful MQTT shutdown did not complete; the broker publishes the last will ('offline') " +
                "if the session was established.");
        }
        finally
        {
            client.Dispose();
        }
    }

    /// <summary>Shutdown drain variant of <see cref="PublishStateAsync"/>: failures are Debug-only.</summary>
    private async Task PublishQuietlyAsync(IMqttClient client, SensorStateMessage state, CancellationToken cancellationToken)
    {
        try
        {
            var message = new MqttApplicationMessageBuilder()
                .WithTopic(state.Topic)
                .WithPayload(state.Payload)
                .WithRetainFlag(_retain)
                .WithQualityOfServiceLevel(_qos)
                .Build();

            await client.PublishAsync(message, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to flush state {Topic} during shutdown.", state.Topic);
        }
    }

    /// <summary>
    /// Disconnect wake hook: releases the queue's signal so an idle pump notices an
    /// unexpected disconnect immediately instead of at the next idle poll.
    /// </summary>
    private Task OnClientDisconnectedAsync(MqttClientDisconnectedEventArgs args)
    {
        _queue.NotifyWake();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Builds the MQTT client options from the <c>mqtt</c> config: endpoint, client id,
    /// clean session, LWT (availability topic + <c>offline</c>, retained), credentials
    /// (only when a user is configured — never logged) and TLS (OS-default certificate
    /// validation, or the <c>mqtt.ca_certificate</c> trust chain + managed anchor
    /// re-validation from ticket #33 (see <see cref="ValidateTlsAgainstCaAnchor"/>).
    /// </summary>
    private static MqttClientOptions BuildClientOptions(
        MqttOptions options,
        string clientId,
        string availabilityTopic,
        MqttQualityOfServiceLevel qos,
        MqttPublisherTuning tuning,
        ILogger logger)
    {
        var builder = new MqttClientOptionsBuilder()
            .WithTcpServer(options.Host, options.Port)
            .WithClientId(clientId)
            // Clean session: the publisher keeps no broker-side state; the LWT is registered
            // per CONNECT and the availability messages are retained, so a persistent session
            // (and its session-takeover surprises with duplicate client ids) is not needed.
            .WithCleanSession(true)
            // Last will and testament: the broker publishes 'offline' (retained) on the
            // availability topic when this client disconnects unexpectedly. Graceful stops
            // announce 'offline' explicitly and send a normal DISCONNECT instead.
            .WithWillTopic(availabilityTopic)
            .WithWillPayload(MqttTopicLayout.OfflinePayload)
            .WithWillRetain(true)
            .WithWillQualityOfServiceLevel(qos)
            .WithTimeout(tuning.ConnectTimeout)
            .WithKeepAlivePeriod(tuning.KeepAlivePeriod);

        if (!string.IsNullOrWhiteSpace(options.User))
        {
            // Security (ticket #4): credentials are handed to the client here and nowhere
            // else — no log template renders them.
            builder = builder.WithCredentials(options.User, options.Password);
        }

        // Ticket #33: the CA validation runs regardless of the tls flag — a configured
        // ca_certificate without tls: true is a config error (fail fast), and a
        // missing/unreadable/invalid file must never be silently ignored. Absent key →
        // null trust chain → OS-default validation (unchanged behavior).
        var trustChain = LoadCaTrustChain(options);

        if (options.Tls)
        {
            // MQTTnet 5 consumes WithTrustChain as a CustomRootTrust chain policy — it
            // REPLACES OS trust validation (the file's certificate becomes the connection's
            // sole trust anchor; a leaf-only file breaks chain building except for
            // self-signed certs). That policy drives the TLS stack's own validation on
            // Unix — but NOT on affected Windows builds: there is a tracked runtime
            // issue (under investigation) where the handshake-time chain engine appears
            // to ignore custom trust stores (a standalone X509Chain.Build with the same
            // policy succeeds where the handshake reports PartialChain /
            // CERT_E_CHAINING — dotnet/runtime#139479, open, minimal repro attached;
            // ticket #33). So when an anchor IS
            // configured, a custom validation handler re-decides trust in managed code
            // against that anchor (ValidateTlsAgainstCaAnchor) — platform-uniform
            // semantics: "the peer certificate must chain to the configured CA" (every
            // handshake, error-free ones included — an OS-trusted certificate must not
            // slip through an anchor that rejects it). Without
            // an anchor, no handler is installed and MQTTnet's strict default validation
            // applies unchanged. The trust chain lives with the client options for the
            // publisher's whole lifetime (every reconnect re-handshakes with it), so the
            // certificate is deliberately not disposed here.
            builder = builder.WithTlsOptions(tls =>
            {
                tls.UseTls(true);
                if (trustChain is not null)
                {
                    tls.WithTrustChain(trustChain);
                    tls.WithCertificateValidationHandler(
                        args => ValidateTlsAgainstCaAnchor(args, trustChain, logger));
                }
            });
        }

        return builder.Build();
    }

    /// <summary>
    /// Loads the configured CA certificate (<c>mqtt.ca_certificate</c>, ticket #33) into the
    /// trust chain handed to MQTTnet's TLS options. Returns <c>null</c> when no CA is
    /// configured (OS-default certificate validation — the unchanged pre-#33 behavior).
    /// <para>
    /// <b>Fail-fast design:</b> every misconfiguration aborts startup with a clear error
    /// instead of being silently ignored — a telemetry daemon that quietly drops its CA
    /// setting would fail much later (or worse, against the wrong trust model):
    /// <list type="bullet">
    /// <item><description>CA set without <c>tls: true</c> → error (the knob is meaningless
    /// without TLS; most likely a leftover or a typo'd <c>tls</c> value).</description></item>
    /// <item><description>File missing / unreadable / not a valid PEM certificate → error
    /// naming the configured path.</description></item>
    /// </list>
    /// The publisher is only constructed when publishing is enabled, so a disabled config
    /// (<c>enabled: false</c>) never validates the CA file at all.
    /// </para>
    /// </summary>
    private static X509Certificate2Collection? LoadCaTrustChain(MqttOptions options)
    {
        var caPath = options.CaCertificate?.Trim();
        if (string.IsNullOrEmpty(caPath))
        {
            return null; // no CA configured → OS-default validation (unchanged behavior)
        }

        if (!options.Tls)
        {
            throw new InvalidOperationException(
                "mqtt.ca_certificate is set but mqtt.tls is false — the CA certificate is only used " +
                "for TLS connections. Set mqtt.tls: true or remove mqtt.ca_certificate.");
        }

        X509Certificate2 certificate;
        try
        {
            // X509CertificateLoader (the .NET 9+ replacement for the obsolete
            // X509Certificate2 constructors) accepts PEM-encoded certificate files; a file
            // with multiple PEM blocks yields the first certificate. The path is echoed
            // into the message — it is a file path, not a secret, and the error is only
            // actionable with it.
            certificate = X509CertificateLoader.LoadCertificateFromFile(caPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new InvalidOperationException(
                $"mqtt.ca_certificate could not be loaded from '{caPath}': {ex.Message} " +
                "(the file must be PEM-encoded: -----BEGIN CERTIFICATE-----).",
                ex);
        }

        return new X509Certificate2Collection(certificate);
    }

    /// <summary>
    /// TLS certificate validation handler for connections with a configured
    /// <c>mqtt.ca_certificate</c> anchor (ticket #33, Windows fix). MQTTnet's strict
    /// default handler (<see cref="MqttClientDefaultCertificateValidationHandler.Handle"/>)
    /// accepts error-free handshakes only — but on Windows the handshake's own chain
    /// validation may reject a certificate the configured anchor would trust (Schannel's
    /// handshake-time engine does not consult custom trust stores; see
    /// <see cref="BuildClientOptions"/>). This handler keeps the anchor semantics
    /// platform-uniform:
    /// <list type="bullet">
    /// <item><description>no peer certificate / hostname mismatch → absolute reject —
    /// the chain policy cannot express name binding, so an anchor must never override it.</description></item>
    /// <item><description>everything else — error-free handshakes INCLUDED → re-decide
    /// trust in managed code against the configured anchor (<see cref="ChainsToCaAnchor"/>):
    /// the anchor IS the operator's configured trust boundary. There is no short-circuit
    /// for error-free handshakes: on affected Windows builds the handshake validates
    /// against OS trust (dotnet/runtime#139479), so a certificate chaining to a public
    /// root would otherwise be accepted despite not chaining to the anchor.</description></item>
    /// </list>
    /// Without a configured anchor this handler is not installed — MQTTnet's default
    /// validation applies unchanged.
    /// </summary>
    private static bool ValidateTlsAgainstCaAnchor(
        MqttClientCertificateValidationEventArgs args,
        X509Certificate2Collection trustChain,
        ILogger logger)
    {
        if (args.Certificate is null || args.SslPolicyErrors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable))
        {
            return false; // no peer certificate presented — nothing to anchor
        }

        if (args.SslPolicyErrors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
        {
            return false;
        }

        // SslStream materializes peer certificates as X509Certificate2 in practice; the
        // base type carries no DER for the identity comparison — defensive reject.
        if (args.Certificate is not X509Certificate2 leafCertificate)
        {
            return false;
        }

        // NO error-free short-circuit: even a None handshake is re-decided against the
        // anchor. On affected Windows builds the handshake validates against the OS trust
        // store (dotnet/runtime#139479), so a certificate chaining to a PUBLIC root would
        // report None and slip through an anchor that rejects it — the same class of
        // silent platform divergence this handler exists to eliminate, in the opposite
        // direction. Cost: one chain build per full handshake (TLS 1.3 session resumption
        // skips re-validation anyway; reconnects are backoff-spaced).
        //
        // Log the decision in both directions: a pinned anchor that rejects the peer
        // certificate is an actionable misconfiguration (wrong CA file), and the reason
        // is otherwise invisible (MQTTnet's default handler does not log; the connect
        // exception only says "rejected by the validation callback"). The rate is bounded
        // by the reconnect backoff (capped at ReconnectBackoff.MaxDelay).
        var trusted = ChainsToCaAnchor(leafCertificate, args.Chain, trustChain);
        if (trusted)
        {
            logger.LogDebug(
                "TLS: peer certificate chains to the configured mqtt.ca_certificate anchor — accepting via managed re-validation (handshake validation reported {Errors}; ticket #33).",
                args.SslPolicyErrors);
        }
        else
        {
            logger.LogWarning(
                "TLS: peer certificate does not chain to the configured mqtt.ca_certificate anchor — rejecting (handshake validation reported {Errors}; verify the file contains the CA certificate the broker's certificate chains to.)",
                args.SslPolicyErrors);
        }

        return trusted;
    }

    /// <summary>
    /// Pure-crypto core of the managed re-validation (ticket #33): does <paramref name="leaf"/>
    /// chain to one of <paramref name="anchors"/> under a CustomRootTrust policy? Certificates
    /// the peer presented along the way (<paramref name="peerChain"/>, every element except
    /// the leaf itself — intermediates) populate the ExtraStore so a chain through them can
    /// complete. Revocation is deliberately NOT checked here: with a pinned anchor the CA file
    /// IS the trust decision (private/self-signed CAs typically expose no CRL/OCSP endpoints;
    /// MQTTnet's default path — no anchor — keeps its stricter revocation handling).
    /// Hostname binding is the caller's job (see <see cref="ValidateTlsAgainstCaAnchor"/>).
    /// </summary>
    internal static bool ChainsToCaAnchor(
        X509Certificate2 leaf,
        X509Chain? peerChain,
        X509Certificate2Collection anchors)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        foreach (var anchor in anchors)
        {
            chain.ChainPolicy.CustomTrustStore.Add(anchor);
        }

        if (peerChain is not null)
        {
            foreach (var element in peerChain.ChainElements)
            {
                // X509ChainElement.Certificate is statically X509Certificate2 on every
                // framework version (API guarantee) — no defensive cast needed. Skip the
                // leaf itself (it is the chain build target); every other element the peer
                // presented (intermediates) may complete the chain to an anchor.
                var elementCertificate = element.Certificate;
                if (IsSameCertificate(elementCertificate, leaf))
                {
                    continue;
                }

                chain.ChainPolicy.ExtraStore.Add(elementCertificate);
            }
        }

        return chain.Build(leaf);
    }

    /// <summary>
    /// Certificate identity comparison for the ExtraStore skip: DER equality (covers
    /// re-materialized instances as well as identical ones).
    /// </summary>
    private static bool IsSameCertificate(X509Certificate2 a, X509Certificate2 b) =>
        a.RawData.AsSpan().SequenceEqual(b.RawData);

    private static MqttQualityOfServiceLevel MapQos(int qos) => qos switch
    {
        0 => MqttQualityOfServiceLevel.AtMostOnce,
        2 => MqttQualityOfServiceLevel.ExactlyOnce,
        _ => MqttQualityOfServiceLevel.AtLeastOnce, // 1 (config-validated) + defensive fallback
    };
}
