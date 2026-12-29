using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Cpt.Mqtt;
using Microsoft.Extensions.Logging;
using MQTTnet.Server;

namespace Cpt.Tests.Mqtt;

/// <summary>
/// Shared test infrastructure for the MQTT tests (ticket #4): a random free TCP port
/// helper, an embedded <see cref="MqttServer"/> broker with broker-side message capture
/// (MQTTnet's <c>InterceptingPublishAsync</c> — it sees every inbound publish exactly as
/// sent, including broker-generated last-will messages, without affecting delivery), a
/// capturing <see cref="ILogger{TCategoryName}"/> and a recording
/// <see cref="ISensorPublisher"/>. No mocking frameworks — same style as the sampling
/// test doubles.
/// </summary>
internal static class MqttTestInfrastructure
{
    /// <summary>
    /// Reserves a random free TCP port on localhost (bind port 0 → read the assigned port →
    /// release). The bind-then-release window is negligible on loopback; every integration
    /// test gets its own broker so suites can run in parallel.
    /// </summary>
    public static int GetFreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>Standard tuning for integration tests: short delays/queues, pinned hostname.</summary>
    public static MqttPublisherTuning CreateTestTuning(int queueCapacity = 64, string hostName = "TestHost") => new()
    {
        ConnectTimeout = TimeSpan.FromSeconds(2),
        KeepAlivePeriod = TimeSpan.FromSeconds(2),
        IdlePollInterval = TimeSpan.FromMilliseconds(50),
        ShutdownTimeout = TimeSpan.FromSeconds(3),
        QueueCapacity = queueCapacity,
        // Deterministic backoff: random 0.5 → jitter factor exactly 1.0 → delays 50/100/200/200... ms.
        Backoff = new ReconnectBackoff(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200), 0.1, () => 0.5),
        HostName = hostName,
    };

    /// <summary>
    /// Self-signed ECDSA (P-256) certificate valid for <c>localhost</c> and <c>127.0.0.1</c>
    /// (SAN) — ticket #33 TLS tests: the embedded broker presents it, the client trusts it
    /// via <c>mqtt.ca_certificate</c>. ECDSA keeps key generation in the millisecond range
    /// so the suite stays fast; the certificate is only used for loopback handshakes.
    /// The key is PFX-materialized (see below) so the certificate also works as a
    /// Schannel SERVER certificate on Windows.
    /// </summary>
    public static X509Certificate2 CreateSelfSignedLoopbackCertificate()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        // CertificateRequest is NOT IDisposable in .NET 10 (no disposable state left).
        var request = new CertificateRequest("CN=localhost", ecdsa, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(30));

        // Schannel (Windows) cannot use the EPHEMERAL private key CertificateRequest
        // produces: a server-side handshake fails credential acquisition with
        // 0x8009030E ("No credentials are available in the security package") and drops
        // the connection mid-handshake — observed on windows CI as the client seeing an
        // EOF before any certificate validation ran (the Schannel limitation behind
        // dotnet/runtime#23749 — closed 2020 as an OS-side tracking issue — is current;
        // see "Handshake failed with ephemeral keys" in the SslStream troubleshooting
        // guide; the same stack as MQTTnet issue #1140). The PFX
        // round-trip materializes the key in a form Schannel accepts. It preserves the
        // certificate bytes exactly (RawData and PEM verified identical), so the
        // chain-validation consumers of this certificate are unaffected.
        var pfx = certificate.Export(X509ContentType.Pfx);
        certificate.Dispose();
        return X509CertificateLoader.LoadPkcs12(pfx, null);
    }

    /// <summary>
    /// Writes the certificate as a PEM file (the <c>mqtt.ca_certificate</c> format:
    /// <c>-----BEGIN CERTIFICATE-----</c>) into <paramref name="directory"/> and returns the
    /// file path.
    /// </summary>
    public static string WriteCertificatePemFile(X509Certificate2 certificate, string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"ca-{Guid.NewGuid():N}.pem");
        File.WriteAllText(path, certificate.ExportCertificatePem());
        return path;
    }

    /// <summary>
    /// A minimal private CA for the anchor re-validation tests (ticket #33): a self-signed
    /// ECDSA root plus a <c>localhost</c>/<c>127.0.0.1</c> leaf certificate signed by it.
    /// The leaf's SANs mirror <see cref="CreateSelfSignedLoopbackCertificate"/>. The keys are
    /// disposed with their request scopes — the returned certificates are used for
    /// public-key-only operations (chain validation) in the tests.
    /// </summary>
    public static (X509Certificate2 Root, X509Certificate2 Leaf) CreatePrivateCaAndLeaf()
    {
        // ONE validity window for the whole PKI: the BCL rejects a certificate whose
        // notAfter outlives its issuer's — computing UtcNow per certificate races the
        // clock (observed: leaf notAfter 1s past the root's → ArgumentException).
        var notBefore = DateTimeOffset.UtcNow.AddDays(-1);
        var notAfter = DateTimeOffset.UtcNow.AddDays(30);

        using var rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var rootRequest = new CertificateRequest("CN=cpt-test-ca", rootKey, HashAlgorithmName.SHA256);
        AddCaExtensions(rootRequest);
        var root = rootRequest.CreateSelfSigned(notBefore, notAfter);

        using var leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var leafRequest = new CertificateRequest("CN=localhost", leafKey, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        leafRequest.CertificateExtensions.Add(san.Build());
        var leaf = leafRequest.Create(
            root,
            notBefore,
            notAfter,
            Guid.NewGuid().ToByteArray()); // serial number: any unique value for test certs

        return (root, leaf);
    }

    /// <summary>
    /// A three-level PKI for the intermediate-chain tests: root CA (self-signed) →
    /// intermediate CA (signed by the root) → leaf (signed by the intermediate, with
    /// localhost/127.0.0.1 SANs). Same disposal note as <see cref="CreatePrivateCaAndLeaf"/>.
    /// </summary>
    public static (X509Certificate2 Root, X509Certificate2 Intermediate, X509Certificate2 Leaf) CreateCaChain()
    {
        var notBefore = DateTimeOffset.UtcNow.AddDays(-1);
        var notAfter = DateTimeOffset.UtcNow.AddDays(30);

        using var rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var rootRequest = new CertificateRequest("CN=cpt-test-ca-root", rootKey, HashAlgorithmName.SHA256);
        AddCaExtensions(rootRequest);
        var root = rootRequest.CreateSelfSigned(notBefore, notAfter);

        using var intermediateKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var intermediateRequest = new CertificateRequest("CN=cpt-test-ca-intermediate", intermediateKey, HashAlgorithmName.SHA256);
        AddCaExtensions(intermediateRequest);
        // CertificateRequest.Create returns a certificate WITHOUT the request's private
        // key (unlike CreateSelfSigned) — re-attach it: the leaf below must be signed
        // with the intermediate's key.
        var intermediate = intermediateRequest.Create(
            root,
            notBefore,
            notAfter,
            Guid.NewGuid().ToByteArray())
            .CopyWithPrivateKey(intermediateKey);

        using var leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var leafRequest = new CertificateRequest("CN=localhost", leafKey, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        leafRequest.CertificateExtensions.Add(san.Build());
        var leaf = leafRequest.Create(
            intermediate,
            notBefore,
            notAfter,
            Guid.NewGuid().ToByteArray());

        return (root, intermediate, leaf);
    }

    /// <summary>
    /// CA extensions for a test root/intermediate: basic constraints (cA=TRUE), the
    /// keyCertSign/cRLSign key usage and the subject key identifier. .NET 10's
    /// CreateSelfSigned adds NONE of these — and CertificateRequest.Create requires the
    /// basic constraints on any issuer certificate (observed: ArgumentException without).
    /// </summary>
    private static void AddCaExtensions(CertificateRequest request)
    {
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, false, 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, critical: true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));
    }
}

/// <summary>One message as the broker received it (broker-side capture).</summary>
/// <param name="ClientId">The publishing client's id.</param>
/// <param name="Topic">The full topic.</param>
/// <param name="Payload">UTF-8 decoded payload.</param>
/// <param name="Retain">The retain flag as published.</param>
/// <param name="Qos">The QoS level as published.</param>
internal sealed record CapturedMessage(string ClientId, string Topic, string Payload, bool Retain, MQTTnet.Protocol.MqttQualityOfServiceLevel Qos);

/// <summary>
/// Embedded MQTTnet broker for integration tests: random localhost port, thread-safe
/// broker-side capture of every inbound publish (including last-will messages) and of
/// client disconnect events (clean vs. not-clean — the LWT signal).
/// </summary>
internal sealed class EmbeddedBroker : IAsyncDisposable
{
    private readonly MqttServer _server;
    private readonly List<CapturedMessage> _captured = [];
    private readonly List<(string ClientId, MqttClientDisconnectType DisconnectType)> _disconnects = [];
    private readonly Lock _gate = new();

    private EmbeddedBroker(MqttServer server, int port)
    {
        _server = server;
        Port = port;
    }

    public static async Task<EmbeddedBroker> StartAsync(int port, X509Certificate2? serverCertificate = null)
    {
        // Loopback-only bind (IPv4 on 127.0.0.1, IPv6 disabled): the integration clients
        // connect to "127.0.0.1", so no localhost-resolution ambiguity (IPv4 vs. IPv6) can
        // make a green suite flaky across platforms — and no wildcard bind can collide with
        // a dual-stack IPv6 socket on Windows.
        //
        // Ticket #33: with a serverCertificate the broker endpoint is TLS-encrypted (the
        // certificate is presented to the client); without one it stays plain TCP.
        var builder = new MqttServerOptionsBuilder()
            .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback)
            .WithDefaultEndpointBoundIPV6Address(IPAddress.None);

        if (serverCertificate is null)
        {
            builder = builder.WithDefaultEndpoint().WithDefaultEndpointPort(port);
        }
        else
        {
            builder = builder
                .WithEncryptedEndpoint()
                .WithEncryptedEndpointBoundIPAddress(IPAddress.Loopback)
                .WithEncryptedEndpointBoundIPV6Address(IPAddress.None)
                .WithEncryptedEndpointPort(port)
                .WithEncryptionCertificate(serverCertificate);
        }

        var options = builder.Build();

        var server = new MqttServerFactory().CreateMqttServer(options);
        var broker = new EmbeddedBroker(server, port);

        // Broker-side capture: sees every inbound publish exactly as sent (retain/QoS flags
        // included) and does not affect delivery (ProcessPublish defaults to true). Last-will
        // messages published BY the broker on unexpected disconnects pass through as well.
        server.InterceptingPublishAsync += args =>
        {
            var message = args.ApplicationMessage;
            var captured = new CapturedMessage(
                args.ClientId ?? "",
                message.Topic,
                Encoding.UTF8.GetString(message.Payload),
                message.Retain,
                message.QualityOfServiceLevel);

            lock (broker._gate)
            {
                broker._captured.Add(captured);
            }

            return Task.CompletedTask;
        };

        server.ClientDisconnectedAsync += args =>
        {
            lock (broker._gate)
            {
                broker._disconnects.Add((args.ClientId ?? "", args.DisconnectType));
            }

            return Task.CompletedTask;
        };

        await server.StartAsync();
        return broker;
    }

    /// <summary>Port the broker listens on.</summary>
    public int Port { get; }

    /// <summary>All captured messages in arrival order (snapshot).</summary>
    public IReadOnlyList<CapturedMessage> Captured
    {
        get
        {
            lock (_gate)
            {
                return _captured.ToList();
            }
        }
    }

    /// <summary>Captured messages whose topic ends with <c>/state</c> (sensor states only).</summary>
    public IReadOnlyList<CapturedMessage> CapturedStates =>
        Captured.Where(message => message.Topic.EndsWith("/state", StringComparison.Ordinal)).ToList();

    /// <summary>Captured availability messages (topic ends with <c>/availability</c>).</summary>
    public IReadOnlyList<CapturedMessage> CapturedAvailability =>
        Captured.Where(message => message.Topic.EndsWith("/availability", StringComparison.Ordinal)).ToList();

    /// <summary>
    /// Captured Home Assistant discovery config messages (topic ends with <c>/config</c> —
    /// ticket #5; sensor keys are single topic levels, so this cannot collide with state
    /// or availability topics).
    /// </summary>
    public IReadOnlyList<CapturedMessage> CapturedDiscovery =>
        Captured.Where(message => message.Topic.EndsWith("/config", StringComparison.Ordinal)).ToList();

    /// <summary>Client disconnects as the broker observed them (snapshot).</summary>
    public IReadOnlyList<(string ClientId, MqttClientDisconnectType DisconnectType)> Disconnects
    {
        get
        {
            lock (_gate)
            {
                return _disconnects.ToList();
            }
        }
    }

    /// <summary>
    /// Forces a disconnect of <paramref name="clientId"/> broker-side. The client receives
    /// no DISCONNECT packet of its own, so the broker treats it as an unexpected disconnect
    /// and publishes the client's last will — the LWT delivery path under test.
    /// </summary>
    public Task DisconnectClientAsync(string clientId) =>
        _server.DisconnectClientAsync(clientId, new MqttServerClientDisconnectOptions());

    public async ValueTask DisposeAsync()
    {
        await _server.StopAsync(new MqttServerFactory().CreateMqttServerStopOptionsBuilder().Build());
    }
}

/// <summary>
/// Captures every logged event (level + rendered message + exception text) for a given
/// category so the publisher's logging behavior (state-change-based failure logs,
/// credential safety) can be asserted without a real logger. The exception text is
/// captured too because the production sink (Serilog console, default template) appends
/// <c>{Exception}</c> — a secret inside an exception message would reach real logs.
/// </summary>
internal sealed class CapturingPublisherLogger : ILogger<MqttPublisher>
{
    private readonly List<(LogLevel Level, string Message, string? Exception)> _entries = [];
    private readonly Lock _lock = new();

    public IReadOnlyList<(LogLevel Level, string Message, string? Exception)> Entries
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
            _entries.Add((logLevel, formatter(state, exception), exception?.ToString()));
        }
    }
}

/// <summary>
/// Records the batches handed to the publisher by the sampling loop (worker wiring tests).
/// Ticket #42: also records the full <see cref="SensorBatch"/> (collection-completeness
/// context) of every batch.
/// </summary>
internal sealed class RecordingSensorPublisher : ISensorPublisher
{
    private readonly List<IReadOnlyList<Cpt.Core.Sensors.HardwareSensor>> _batches = [];
    private readonly List<SensorBatch> _recordedBatches = [];
    private readonly Lock _lock = new();

    public RecordingSensorPublisher(bool isEnabled = true) => IsEnabled = isEnabled;

    public bool IsEnabled { get; }

    public void Enqueue(IReadOnlyList<Cpt.Core.Sensors.HardwareSensor> sensors) =>
        Enqueue(new SensorBatch(sensors, []));

    public void Enqueue(SensorBatch batch)
    {
        lock (_lock)
        {
            _recordedBatches.Add(batch);
            _batches.Add(batch.Sensors);
        }
    }

    /// <summary>All recorded batches (snapshot).</summary>
    public IReadOnlyList<IReadOnlyList<Cpt.Core.Sensors.HardwareSensor>> Batches
    {
        get
        {
            lock (_lock)
            {
                return _batches.ToList();
            }
        }
    }

    /// <summary>
    /// All recorded batches INCLUDING the collection-completeness context (ticket #42 —
    /// failed-collector names), in hand-off order (snapshot).
    /// </summary>
    public IReadOnlyList<SensorBatch> RecordedBatches
    {
        get
        {
            lock (_lock)
            {
                return _recordedBatches.ToList();
            }
        }
    }

    /// <summary>All sensors across all recorded batches, flattened (snapshot).</summary>
    public IReadOnlyList<Cpt.Core.Sensors.HardwareSensor> AllSensors
    {
        get
        {
            lock (_lock)
            {
                return _batches.SelectMany(batch => batch).ToList();
            }
        }
    }
}
