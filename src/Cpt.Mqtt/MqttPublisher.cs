using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Protocol;

namespace Cpt.Mqtt;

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
/// object or a connection string.
/// </para>
/// </summary>
public sealed class MqttPublisher : BackgroundService, ISensorPublisher
{
    /// <summary>Fallback client id when <c>mqtt.client_id</c> is empty (config validation
    /// normally prevents this; defensive for direct API use).</summary>
    internal const string DefaultClientId = "computer-power-tracker";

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

    // Connection-lifecycle state — only touched by the ExecuteAsync thread (plus the
    // DisconnectedAsync wake hook, which only touches the queue's semaphore).
    private bool _wasConnected;
    private bool _connectFailureLogged;
    private bool _publishFailureLogged;
    private int _overflowLogged;

    /// <summary>
    /// DI constructor: everything derives from the <c>mqtt</c> config section; production
    /// tuning defaults apply (see <see cref="MqttPublisherTuning.Default"/>).
    /// </summary>
    public MqttPublisher(MqttOptions options, ILogger<MqttPublisher> logger)
        : this(options, logger, MqttPublisherTuning.Default)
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
        _clientId = string.IsNullOrWhiteSpace(options.ClientId) ? DefaultClientId : options.ClientId.Trim();
        _topicPrefix = MqttTopicLayout.NormalizeTopicPrefix(options.TopicPrefix);
        _hostSegment = MqttTopicLayout.SanitizeHostSegment(tuning.HostName);
        _availabilityTopic = MqttTopicLayout.AvailabilityTopic(_topicPrefix, _hostSegment);
        _qos = MapQos(options.Qos);
        _retain = options.Retain;

        _backoff = tuning.Backoff;
        _queue = new BoundedSensorStateQueue(tuning.QueueCapacity);
        _clientOptions = BuildClientOptions(options, _clientId, _availabilityTopic, _qos, tuning);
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

    /// <inheritdoc />
    public void Enqueue(IReadOnlyList<HardwareSensor> sensors)
    {
        ArgumentNullException.ThrowIfNull(sensors);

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
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var client = _clientFactory();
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
    /// validation; the config schema has no CA-certificate knob).
    /// </summary>
    private static MqttClientOptions BuildClientOptions(
        MqttOptions options,
        string clientId,
        string availabilityTopic,
        MqttQualityOfServiceLevel qos,
        MqttPublisherTuning tuning)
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

        if (options.Tls)
        {
            builder = builder.WithTlsOptions(tls => tls.UseTls(true));
        }

        return builder.Build();
    }

    private static MqttQualityOfServiceLevel MapQos(int qos) => qos switch
    {
        0 => MqttQualityOfServiceLevel.AtMostOnce,
        2 => MqttQualityOfServiceLevel.ExactlyOnce,
        _ => MqttQualityOfServiceLevel.AtLeastOnce, // 1 (config-validated) + defensive fallback
    };
}
