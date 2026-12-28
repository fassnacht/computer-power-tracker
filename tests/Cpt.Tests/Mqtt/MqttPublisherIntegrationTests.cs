using System.Security.Cryptography.X509Certificates;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.Mqtt;
using Cpt.Tests.Configuration;
using Cpt.Tests.Sampling;
using Microsoft.Extensions.Logging;
using MQTTnet.Protocol;
using MQTTnet.Server;

namespace Cpt.Tests.Mqtt;

/// <summary>
/// Integration tests against MQTTnet's embedded broker (ticket #4): connect + publish with
/// broker-side capture, availability (retained <c>online</c> on connect, LWT <c>offline</c>
/// on unexpected disconnect, explicit <c>offline</c> + clean disconnect on graceful stop),
/// reconnect with short injected backoff, the bounded offline queue (drop-oldest,
/// flush-on-reconnect) and — ticket #33 — TLS broker validation via
/// <c>mqtt.ca_certificate</c> (self-signed broker cert accepted through the trust chain,
/// rejected by OS-default validation without it). Also the security requirement:
/// credentials never appear in logs. All tests use random free localhost ports and
/// sub-second injected delays.
/// </summary>
public class MqttPublisherIntegrationTests
{
    private const string AvailabilityTopic = "cpt/testhost/availability";

    private static MqttOptions CreateOptions(int port, string clientId) => new()
    {
        // Literal loopback IPv4: never let "localhost" resolve to ::1 first (the test
        // broker binds IPv4 loopback only) — deterministic on every platform.
        Host = "127.0.0.1",
        Port = port,
        ClientId = clientId,
        TopicPrefix = "cpt",
        Qos = 1,
        Retain = true,
    };

    private static HardwareSensor Sensor(string key, double value) =>
        SamplingTestDoubles.Sensor(key, ComponentGroup.Cpu, SensorType.Power, value, key);

    [Fact]
    public async Task Connect_PublishesSensorStates_VerifiedBrokerSide()
    {
        var port = MqttTestInfrastructure.GetFreeTcpPort();
        var broker = await EmbeddedBroker.StartAsync(port);
        var logger = new CapturingPublisherLogger();
        var publisher = new MqttPublisher(CreateOptions(port, "cpt-publish-test"), logger, MqttTestInfrastructure.CreateTestTuning());

        await publisher.StartAsync(CancellationToken.None);
        try
        {
            publisher.Enqueue([Sensor("cpu-0.package_power0", 62.5), Sensor("cpu-1.core_power", 30.0)]);

            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.CapturedStates.Count >= 2,
                timeoutMilliseconds: 5000,
                because: "both sensor states should reach the broker");

            var cpu0 = Assert.Single(broker.CapturedStates, s => s.Topic == "cpt/testhost/cpu-0.package_power0/state");
            Assert.Contains("\"value\":62.5", cpu0.Payload, StringComparison.Ordinal);
            Assert.True(cpu0.Retain, "mqtt.retain defaults to true — states are retained");
            Assert.Equal(MqttQualityOfServiceLevel.AtLeastOnce, cpu0.Qos); // mqtt.qos defaults to 1
            Assert.Equal("cpt-publish-test", cpu0.ClientId);

            Assert.Contains(broker.CapturedStates, s => s.Topic == "cpt/testhost/cpu-1.core_power/state");
        }
        finally
        {
            await publisher.StopAsync(CancellationToken.None);
            publisher.Dispose();
            await broker.DisposeAsync();
        }
    }

    [Fact]
    public async Task Connect_AnnouncesOnlineRetainedOnTheAvailabilityTopic()
    {
        var port = MqttTestInfrastructure.GetFreeTcpPort();
        var broker = await EmbeddedBroker.StartAsync(port);
        var publisher = new MqttPublisher(
            CreateOptions(port, "cpt-online-test"), new CapturingPublisherLogger(), MqttTestInfrastructure.CreateTestTuning());

        await publisher.StartAsync(CancellationToken.None);
        try
        {
            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.CapturedAvailability.Count >= 1,
                timeoutMilliseconds: 5000,
                because: "the publisher should announce 'online' on connect");

            var online = Assert.Single(broker.CapturedAvailability, m => m.Payload == MqttTopicLayout.OnlinePayload);
            Assert.Equal(AvailabilityTopic, online.Topic);
            Assert.True(online.Retain, "availability announcements are retained for late subscribers");
            Assert.Equal("cpt-online-test", online.ClientId);
        }
        finally
        {
            await publisher.StopAsync(CancellationToken.None);
            publisher.Dispose();
            await broker.DisposeAsync();
        }
    }

    [Fact]
    public async Task UnexpectedDisconnect_BrokerPublishesLastWill_PublisherReconnectsAndAnnouncesOnlineAgain()
    {
        var port = MqttTestInfrastructure.GetFreeTcpPort();
        var broker = await EmbeddedBroker.StartAsync(port);
        var publisher = new MqttPublisher(
            CreateOptions(port, "cpt-will-test"), new CapturingPublisherLogger(), MqttTestInfrastructure.CreateTestTuning());

        await publisher.StartAsync(CancellationToken.None);
        try
        {
            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.CapturedAvailability.Any(m => m.Payload == MqttTopicLayout.OnlinePayload),
                timeoutMilliseconds: 5000,
                because: "the publisher should be connected and announced");

            // Force an unexpected disconnect broker-side: the client sends no DISCONNECT,
            // so the broker must publish the registered last will.
            await broker.DisconnectClientAsync("cpt-will-test");

            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.CapturedAvailability.Any(m => m.Payload == MqttTopicLayout.OfflinePayload),
                timeoutMilliseconds: 5000,
                because: "the broker should publish the last will ('offline')");

            var will = Assert.Single(broker.CapturedAvailability, m => m.Payload == MqttTopicLayout.OfflinePayload);
            Assert.Equal(AvailabilityTopic, will.Topic);
            Assert.True(will.Retain, "the last will is retained");
            Assert.Equal("cpt-will-test", will.ClientId); // published as the disconnected client

            // The publisher reconnects (backoff was reset on the first connect → fast retry)
            // and announces 'online' again.
            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.CapturedAvailability.Count(m => m.Payload == MqttTopicLayout.OnlinePayload) >= 2,
                timeoutMilliseconds: 8000,
                because: "the publisher should reconnect and re-announce 'online'");

            // Sensor states flow again after the reconnect.
            publisher.Enqueue([Sensor("cpu-0.package_power0", 10.0)]);
            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.CapturedStates.Count >= 1,
                timeoutMilliseconds: 5000,
                because: "states should publish after the reconnect");
        }
        finally
        {
            await publisher.StopAsync(CancellationToken.None);
            publisher.Dispose();
            await broker.DisposeAsync();
        }
    }

    [Fact]
    public async Task Offline_BoundedQueueDropsOldest_FlushesNewestOnReconnect()
    {
        var port = MqttTestInfrastructure.GetFreeTcpPort(); // broker deliberately NOT started yet
        var logger = new CapturingPublisherLogger();
        var publisher = new MqttPublisher(
            CreateOptions(port, "cpt-queue-test"), logger, MqttTestInfrastructure.CreateTestTuning(queueCapacity: 4));

        EmbeddedBroker? broker = null;
        await publisher.StartAsync(CancellationToken.None);
        try
        {
            // Broker down: the first connect failure is warned about (state-change based).
            await SamplingTestDoubles.WaitUntilAsync(
                () => logger.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("failed", StringComparison.Ordinal)),
                timeoutMilliseconds: 5000,
                because: "the first connect failure should be warned about");

            // 10 states into a capacity-4 queue: only the newest 4 survive (drop-oldest).
            for (var i = 0; i < 10; i++)
            {
                publisher.Enqueue([Sensor($"cpu-0.tmp{i}", i)]);
            }

            Assert.Equal(4, publisher.StateQueue.Count);
            Assert.Equal(6, publisher.StateQueue.DroppedCount);

            // The overflow is warned about ONCE per episode (not per dropped state).
            Assert.Equal(
                1,
                logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("queue is full", StringComparison.Ordinal)));

            // Bring the broker up: the publisher reconnects and flushes the survivors.
            broker = await EmbeddedBroker.StartAsync(port);
            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.CapturedStates.Count >= 4,
                timeoutMilliseconds: 8000,
                because: "the buffered states should flush after the reconnect");

            var topics = broker.CapturedStates.Select(s => s.Topic).ToList();
            Assert.Equal(4, topics.Count); // exactly the survivors — nothing dropped twice, nothing invented
            Assert.Contains(topics, t => t == "cpt/testhost/cpu-0.tmp6/state");
            Assert.Contains(topics, t => t == "cpt/testhost/cpu-0.tmp9/state");
            Assert.DoesNotContain(topics, t => t.Contains("cpu-0.tmp0/", StringComparison.Ordinal));
            Assert.DoesNotContain(topics, t => t.Contains("cpu-0.tmp5/", StringComparison.Ordinal));
        }
        finally
        {
            await publisher.StopAsync(CancellationToken.None);
            publisher.Dispose();
            if (broker is not null)
            {
                await broker.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task GracefulStop_AnnouncesOfflineOnceWithCleanDisconnect_NoLastWill()
    {
        var port = MqttTestInfrastructure.GetFreeTcpPort();
        var broker = await EmbeddedBroker.StartAsync(port);
        var publisher = new MqttPublisher(
            CreateOptions(port, "cpt-graceful-test"), new CapturingPublisherLogger(), MqttTestInfrastructure.CreateTestTuning());

        var stopped = false;
        try
        {
            await publisher.StartAsync(CancellationToken.None);
            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.CapturedAvailability.Any(m => m.Payload == MqttTopicLayout.OnlinePayload),
                timeoutMilliseconds: 5000,
                because: "the publisher should be connected");

            // Graceful shutdown: drain, announce 'offline' explicitly, disconnect cleanly.
            await publisher.StopAsync(CancellationToken.None);
            publisher.Dispose();
            stopped = true;

            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.CapturedAvailability.Any(m => m.Payload == MqttTopicLayout.OfflinePayload),
                timeoutMilliseconds: 5000,
                because: "the graceful shutdown should announce 'offline'");
            await SamplingTestDoubles.WaitUntilAsync(
                () => broker.Disconnects.Any(d => d.ClientId == "cpt-graceful-test"),
                timeoutMilliseconds: 5000,
                because: "the broker should observe the disconnect");

            // Small settle window: a (wrongly) fired last will would land within milliseconds.
            await Task.Delay(150);

            // Exactly ONE 'offline' — the explicit announcement. The clean DISCONNECT must
            // NOT trigger the LWT (that would mean two 'offline' messages).
            var offlineMessages = broker.CapturedAvailability.Where(m => m.Payload == MqttTopicLayout.OfflinePayload).ToList();
            Assert.Single(offlineMessages);
            Assert.Equal(AvailabilityTopic, offlineMessages[0].Topic);
            Assert.True(offlineMessages[0].Retain);

            // The broker saw a CLEAN disconnect — the LWT only fires for unexpected ones.
            var disconnect = Assert.Single(broker.Disconnects, d => d.ClientId == "cpt-graceful-test");
            Assert.Equal(MqttClientDisconnectType.Clean, disconnect.DisconnectType);
        }
        finally
        {
            if (!stopped)
            {
                // A timeout/assertion failure above must not leave the publisher running
                // against a broker that is about to be torn down.
                await publisher.StopAsync(CancellationToken.None);
                publisher.Dispose();
            }

            await broker.DisposeAsync();
        }
    }

    [Fact]
    public async Task ConnectionFailures_NeverLogCredentials()
    {
        var port = MqttTestInfrastructure.GetFreeTcpPort(); // no broker: every attempt fails
        var logger = new CapturingPublisherLogger();
        var options = CreateOptions(port, "cpt-cred-test");
        options.User = "cpt-user";
        options.Password = "sup3r-s3cret!";

        var publisher = new MqttPublisher(options, logger, MqttTestInfrastructure.CreateTestTuning());
        await publisher.StartAsync(CancellationToken.None);
        try
        {
            await SamplingTestDoubles.WaitUntilAsync(
                () => logger.Entries.Any(e => e.Level == LogLevel.Warning),
                timeoutMilliseconds: 5000,
                because: "the first connect failure should be warned about");

            // Let a few more (Debug-level) failures land, then inspect EVERY log entry.
            await Task.Delay(300);

            foreach (var entry in logger.Entries)
            {
                // Message AND exception text: the production sink (Serilog console default
                // template) appends {Exception}, so a secret inside an exception message
                // would reach real logs — both surfaces must be credential-free.
                Assert.DoesNotContain("sup3r-s3cret!", entry.Message, StringComparison.Ordinal);
                Assert.DoesNotContain("cpt-user", entry.Message, StringComparison.Ordinal);
                if (entry.Exception is not null)
                {
                    Assert.DoesNotContain("sup3r-s3cret!", entry.Exception, StringComparison.Ordinal);
                    Assert.DoesNotContain("cpt-user", entry.Exception, StringComparison.Ordinal);
                }
            }

            // Sanity: the failure warning was actually emitted (assertions above are meaningful).
            Assert.Contains(
                logger.Entries,
                e => e.Level == LogLevel.Warning && e.Message.Contains("failed", StringComparison.Ordinal));
        }
        finally
        {
            await publisher.StopAsync(CancellationToken.None);
            publisher.Dispose();
        }
    }

    [Fact]
    public async Task Tls_SelfSignedBroker_WithCaCertificate_ConnectsAndPublishes()
    {
        // Ticket #33 end-to-end proof against the real MQTTnet stack: the broker presents
        // a self-signed certificate; the client trusts it because mqtt.ca_certificate
        // feeds MQTTnet's TLS trust chain (WithTrustChain → default certificate
        // validation handler). Without the knob this exact handshake is rejected (next
        // test).
        var port = MqttTestInfrastructure.GetFreeTcpPort();
        using var temp = new TempDirectory();
        using var certificate = MqttTestInfrastructure.CreateSelfSignedLoopbackCertificate();
        var caPath = MqttTestInfrastructure.WriteCertificatePemFile(certificate, temp.RootPath);

        var broker = await EmbeddedBroker.StartAsync(port, certificate);
        var options = CreateOptions(port, "cpt-tls-ca-test");
        options.Tls = true;
        options.CaCertificate = caPath;
        var logger = new CapturingPublisherLogger();
        var publisher = new MqttPublisher(options, logger, MqttTestInfrastructure.CreateTestTuning());

        await publisher.StartAsync(CancellationToken.None);
        try
        {
            publisher.Enqueue([Sensor("cpu-0.package_power0", 42.0)]);

            try
            {
                // Generous timeout: the FIRST TLS handshake in the test process pays the
                // platform's cold-start cost (Schannel/OpenSSL initialization, trust-store
                // enumeration) — on a loaded CI VM that can dwarf the handshake itself.
                await SamplingTestDoubles.WaitUntilAsync(
                    () => broker.CapturedStates.Count >= 1,
                    timeoutMilliseconds: 15000,
                    because: "the TLS connection (self-signed broker cert trusted via mqtt.ca_certificate) should publish");
            }
            catch (TimeoutException)
            {
                // Surface WHY the connection never published: the captured publisher log
                // (connect failures, TLS validation overrides/rejections) is the difference
                // between "flaky CI" and "the anchor re-validation rejected the cert".
                throw new TimeoutException(
                    "TLS positive-control timeout — captured publisher log:\n" +
                    (logger.Entries.Count == 0
                        ? "  (no log entries)"
                        : string.Join(
                            "\n",
                            logger.Entries.Select(e => e.Exception is null
                                ? $"  [{e.Level}] {e.Message}"
                                : $"  [{e.Level}] {e.Message} ({e.Exception})"))));
            }

            var state = Assert.Single(broker.CapturedStates);
            Assert.Equal("cpt/testhost/cpu-0.package_power0/state", state.Topic);
            Assert.Equal("cpt-tls-ca-test", state.ClientId);
        }
        finally
        {
            await publisher.StopAsync(CancellationToken.None);
            publisher.Dispose();
            await broker.DisposeAsync();
        }
    }

    [Fact]
    public async Task Tls_SelfSignedBroker_WithoutCaCertificate_DoesNotConnect()
    {
        // The negative control: OS-default certificate validation (no ca_certificate)
        // must reject the self-signed broker certificate — the publisher warns about the
        // failed attempt and nothing ever reaches the broker.
        var port = MqttTestInfrastructure.GetFreeTcpPort();
        using var certificate = MqttTestInfrastructure.CreateSelfSignedLoopbackCertificate();

        var broker = await EmbeddedBroker.StartAsync(port, certificate);
        var logger = new CapturingPublisherLogger();
        var options = CreateOptions(port, "cpt-tls-no-ca-test");
        options.Tls = true; // no ca_certificate → OS-default validation
        var publisher = new MqttPublisher(options, logger, MqttTestInfrastructure.CreateTestTuning());

        await publisher.StartAsync(CancellationToken.None);
        try
        {
            await SamplingTestDoubles.WaitUntilAsync(
                () => logger.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("failed", StringComparison.Ordinal)),
                timeoutMilliseconds: 5000,
                because: "the untrusted broker certificate should fail the connect attempt (warned once)");

            // Settle window: a (wrongly) accepted connection would announce 'online'
            // within milliseconds — the broker-side capture must stay empty.
            await Task.Delay(250);

            Assert.Empty(broker.Captured);
            Assert.DoesNotContain(
                logger.Entries,
                e => e.Level == LogLevel.Information && e.Message.Contains("Connected", StringComparison.Ordinal));
        }
        finally
        {
            await publisher.StopAsync(CancellationToken.None);
            publisher.Dispose();
            await broker.DisposeAsync();
        }
    }
}
