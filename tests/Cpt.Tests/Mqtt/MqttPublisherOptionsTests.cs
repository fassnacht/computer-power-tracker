using System.Net;
using System.Security.Cryptography.X509Certificates;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.Mqtt;
using Cpt.Tests.Configuration;
using Cpt.Tests.Sampling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Protocol;

namespace Cpt.Tests.Mqtt;

/// <summary>
/// Publisher configuration surface without a broker (ticket #4, enablement/CA/client-id
/// ticket #33): the client options carry the LWT/availability registration, credentials,
/// TLS (OS-default validation or the <c>mqtt.ca_certificate</c> trust chain), QoS mapping
/// and the derived default client id from the <c>mqtt</c> config;
/// <see cref="ServiceCollectionExtensions.AddMqttPublishing"/> activates publishing only
/// when <c>mqtt.enabled</c> is true (the default) and <c>mqtt.host</c> is set (no-op
/// publisher otherwise — zero broker contact).
/// </summary>
public class MqttPublisherOptionsTests
{
    private const string HostSegment = "testhost"; // tuning HostName "TestHost", sanitized

    private static MqttOptions CreateOptions(int port = 1883, string clientId = "cpt-options-test") => new()
    {
        Host = "localhost",
        Port = port,
        ClientId = clientId,
        TopicPrefix = "cpt",
        Qos = 1,
        Retain = true,
    };

    private static MqttPublisher CreatePublisher(MqttOptions options) =>
        new(options, new CapturingPublisherLogger(), MqttTestInfrastructure.CreateTestTuning());

    private static MqttPublisher CreatePublisher(MqttOptions options, MqttPublisherTuning tuning) =>
        new(options, new CapturingPublisherLogger(), tuning);

    private static HardwareSensor Sensor(string key, double value) =>
        SamplingTestDoubles.Sensor(key, ComponentGroup.Cpu, SensorType.Power, value, key);

    [Fact]
    public void ClientOptions_RegisterLastWillOnTheAvailabilityTopic()
    {
        var publisher = CreatePublisher(CreateOptions());
        var options = publisher.ClientOptions;

        // LWT: 'offline' (retained) on <prefix>/<host>/availability — published by the
        // broker on an unexpected disconnect.
        Assert.Equal("cpt/testhost/availability", publisher.AvailabilityTopic);
        Assert.Equal("cpt/testhost/availability", options.WillTopic);
        Assert.Equal(MqttTopicLayout.OfflinePayload, options.WillPayload is { } bytes
            ? System.Text.Encoding.UTF8.GetString(bytes)
            : null);
        Assert.True(options.WillRetain);
        Assert.Equal(MqttQualityOfServiceLevel.AtLeastOnce, options.WillQualityOfServiceLevel); // mqtt.qos 1
    }

    [Theory]
    [InlineData(0, MqttQualityOfServiceLevel.AtMostOnce)]
    [InlineData(1, MqttQualityOfServiceLevel.AtLeastOnce)]
    [InlineData(2, MqttQualityOfServiceLevel.ExactlyOnce)]
    public void Qos_ConfigIntMapsToMqttLevel(int qos, MqttQualityOfServiceLevel expected)
    {
        var options = CreateOptions();
        options.Qos = qos;

        Assert.Equal(expected, CreatePublisher(options).ClientOptions.WillQualityOfServiceLevel);
    }

    [Fact]
    public void ClientId_ConfiguredValueWins_EmptyDerivesPerMachineDefault()
    {
        // Configured id: used verbatim (ticket #4 behavior, unchanged).
        Assert.Equal("custom-id", CreatePublisher(CreateOptions(clientId: "custom-id")).ClientOptions.ClientId);

        // Empty/whitespace (ticket #33): derive the per-machine default from the SAME
        // hostname seam as the topic host segment (tuning HostName "TestHost" →
        // sanitized "testhost") — two machines sharing one broker then never take over
        // each other's sessions with an identical static id.
        Assert.Equal(
            "computer-power-tracker-testhost",
            CreatePublisher(CreateOptions(clientId: "")).ClientOptions.ClientId);
        Assert.Equal(
            "computer-power-tracker-testhost",
            CreatePublisher(CreateOptions(clientId: "   ")).ClientOptions.ClientId);

        // The derivation reuses MqttTopicLayout.SanitizeHostSegment: an odd hostname is
        // sanitized exactly like the topic host segment.
        var oddHostname = CreatePublisher(
            CreateOptions(clientId: ""),
            MqttTestInfrastructure.CreateTestTuning(hostName: "My Laptop!"));
        Assert.Equal("computer-power-tracker-my_laptop", oddHostname.ClientOptions.ClientId);

        // A hostname that sanitizes to nothing falls back to the "unknown" segment.
        var unknownHostname = CreatePublisher(
            CreateOptions(clientId: ""),
            MqttTestInfrastructure.CreateTestTuning(hostName: "///"));
        Assert.Equal("computer-power-tracker-unknown", unknownHostname.ClientOptions.ClientId);
    }

    [Fact]
    public void ProductionConstructor_DeviceName_OverridesHostnameInTopicsAndClientId()
    {
        // Ticket #33 (item 4): mqtt.device_name replaces the machine hostname as the
        // topic host segment AND in the derived default client_id — sanitized exactly
        // like a hostname (MQTTnet-topic-safe, lowercase, runs of odd characters → _).
        var options = CreateOptions(clientId: "");
        options.DeviceName = "Work Laptop! @Home";

        var publisher = new MqttPublisher(options, new CapturingPublisherLogger()); // DI ctor = production tuning

        Assert.Equal("cpt/work_laptop_home/availability", publisher.AvailabilityTopic);
        Assert.Equal("computer-power-tracker-work_laptop_home", publisher.ClientOptions.ClientId);
    }

    [Fact]
    public void ProductionConstructor_WithoutDeviceName_FallsBackToMachineHostname()
    {
        // Backward compat (ticket #33 item 4): absent/whitespace device_name → the
        // machine hostname (sanitized) — exactly the pre-#33 topic/client-id behavior.
        var expectedSegment = MqttTopicLayout.SanitizeHostSegment(Dns.GetHostName());

        var absent = new MqttPublisher(CreateOptions(clientId: ""), new CapturingPublisherLogger());
        Assert.Equal($"cpt/{expectedSegment}/availability", absent.AvailabilityTopic);
        Assert.Equal($"computer-power-tracker-{expectedSegment}", absent.ClientOptions.ClientId);

        var whitespace = CreateOptions(clientId: "");
        whitespace.DeviceName = "   ";
        var whitespacePublisher = new MqttPublisher(whitespace, new CapturingPublisherLogger());
        Assert.Equal($"cpt/{expectedSegment}/availability", whitespacePublisher.AvailabilityTopic);
        Assert.Equal($"computer-power-tracker-{expectedSegment}", whitespacePublisher.ClientOptions.ClientId);
    }

    [Fact]
    public void Credentials_AreOnlyConfiguredWhenAUserIsSet()
    {
        // No user → no credentials on the client at all.
        Assert.Null(CreatePublisher(CreateOptions()).ClientOptions.Credentials);

        var withUser = CreateOptions();
        withUser.User = "broker-user";
        withUser.Password = "broker-pass";
        Assert.NotNull(CreatePublisher(withUser).ClientOptions.Credentials);
    }

    [Fact]
    public void Tls_IsDrivenByConfig()
    {
        var plain = CreatePublisher(CreateOptions()).ClientOptions.ChannelOptions as MqttClientTcpOptions;
        Assert.NotNull(plain);
        Assert.False(plain!.TlsOptions!.UseTls);

        var tlsOptions = CreateOptions();
        tlsOptions.Tls = true;
        var tls = CreatePublisher(tlsOptions).ClientOptions.ChannelOptions as MqttClientTcpOptions;
        Assert.NotNull(tls);
        Assert.True(tls!.TlsOptions!.UseTls);
    }

    [Fact]
    public void Tls_WithoutCaCertificate_UsesOsDefaultValidation()
    {
        // Ticket #33 backward compat: no ca_certificate → TLS as before ticket #33,
        // OS-default certificate validation (no trust chain on the options).
        var options = CreateOptions();
        options.Tls = true;

        var tls = CreatePublisher(options).ClientOptions.ChannelOptions as MqttClientTcpOptions;
        Assert.NotNull(tls);
        Assert.True(tls!.TlsOptions!.UseTls);
        Assert.Null(tls.TlsOptions.TrustChain);
    }

    [Fact]
    public void Tls_WithCaCertificate_WiresTheTrustChainIntoTlsOptions()
    {
        using var temp = new TempDirectory();
        using var certificate = MqttTestInfrastructure.CreateSelfSignedLoopbackCertificate();
        var caPath = MqttTestInfrastructure.WriteCertificatePemFile(certificate, temp.RootPath);

        var options = CreateOptions();
        options.Tls = true;
        options.CaCertificate = caPath;

        var tls = CreatePublisher(options).ClientOptions.ChannelOptions as MqttClientTcpOptions;
        Assert.NotNull(tls);
        Assert.True(tls!.TlsOptions!.UseTls);

        // The configured CA lands in MQTTnet's trust chain (the knob the default
        // certificate-validation handler consumes — verified end-to-end in the TLS
        // integration tests).
        var trustChain = tls.TlsOptions.TrustChain;
        Assert.NotNull(trustChain);
        var ca = Assert.Single(trustChain!.Cast<X509Certificate2>());
        Assert.Equal(certificate.Thumbprint, ca.Thumbprint);
    }

    [Fact]
    public void CaCertificate_MissingFile_FailsFastAtConstruction()
    {
        using var temp = new TempDirectory();

        var options = CreateOptions();
        options.Tls = true;
        options.CaCertificate = Path.Combine(temp.RootPath, "does-not-exist.pem");

        // Fail-fast design (ticket #33): a missing CA file aborts startup with a clear,
        // actionable error instead of being silently ignored.
        var exception = Assert.Throws<InvalidOperationException>(() => CreatePublisher(options));
        Assert.Contains("ca_certificate", exception.Message, StringComparison.Ordinal);
        Assert.Contains("does-not-exist.pem", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CaCertificate_InvalidFile_FailsFastAtConstruction()
    {
        using var temp = new TempDirectory();
        var caPath = Path.Combine(temp.RootPath, "not-a-certificate.pem");
        File.WriteAllText(caPath, "this is not PEM-encoded certificate data");

        var options = CreateOptions();
        options.Tls = true;
        options.CaCertificate = caPath;

        var exception = Assert.Throws<InvalidOperationException>(() => CreatePublisher(options));
        Assert.Contains("ca_certificate", exception.Message, StringComparison.Ordinal);
        Assert.Contains(caPath, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CaCertificate_WithoutTls_FailsFastAtConstruction()
    {
        using var temp = new TempDirectory();
        using var certificate = MqttTestInfrastructure.CreateSelfSignedLoopbackCertificate();
        var caPath = MqttTestInfrastructure.WriteCertificatePemFile(certificate, temp.RootPath);

        var options = CreateOptions(); // Tls stays false
        options.CaCertificate = caPath;

        // The knob is meaningless without TLS — a leftover or a typo'd tls value must be
        // reported, not silently dropped.
        var exception = Assert.Throws<InvalidOperationException>(() => CreatePublisher(options));
        Assert.Contains("mqtt.tls", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TopicPrefix_EmptyFallsBackToCpt()
    {
        var options = CreateOptions();
        options.TopicPrefix = "";

        var publisher = CreatePublisher(options);
        Assert.Equal("cpt/testhost/availability", publisher.AvailabilityTopic);
    }

    [Fact]
    public void Enqueue_BuildsStateMessagesWithConfiguredTopicsAndPayloads()
    {
        var publisher = CreatePublisher(CreateOptions());
        publisher.Enqueue([Sensor("cpu-0.package_power0", 62.5), Sensor("cpu-0.tmp0", 55.0)]);

        Assert.Equal(2, publisher.StateQueue.Count);
        Assert.True(publisher.StateQueue.TryDequeue(out var first));
        Assert.Equal("cpt/testhost/cpu-0.package_power0/state", first.Topic);
        Assert.Contains("\"value\":62.5", first.Payload, StringComparison.Ordinal);
        Assert.True(publisher.StateQueue.TryDequeue(out var second));
        Assert.Equal("cpt/testhost/cpu-0.tmp0/state", second.Topic);
    }

    [Fact]
    public void Constructor_NullArguments_Throw()
    {
        var logger = new CapturingPublisherLogger();
        var tuning = MqttTestInfrastructure.CreateTestTuning();

        Assert.Throws<ArgumentNullException>(() => new MqttPublisher(null!, logger, tuning));
        Assert.Throws<ArgumentNullException>(() => new MqttPublisher(CreateOptions(), null!, tuning));
        Assert.Throws<ArgumentNullException>(() => new MqttPublisher(CreateOptions(), logger, null!));
    }

    [Fact]
    public void AddMqttPublishing_HostSet_RegistersPublisherAsSensorPublisherAndHostedService()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILogger<MqttPublisher>>(new CapturingPublisherLogger());
        services.AddMqttPublishing(CreateOptions());

        using var provider = services.BuildServiceProvider();

        var publisher = provider.GetRequiredService<ISensorPublisher>();
        Assert.IsType<MqttPublisher>(publisher);
        Assert.True(publisher.IsEnabled);

        // The very same instance runs as the hosted service (broker lifecycle).
        var hosted = Assert.Single(provider.GetServices<IHostedService>());
        Assert.Same(publisher, hosted);
    }

    [Fact]
    public void AddMqttPublishing_HostUnset_RegistersNoOpPublisherWithoutHostedService()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILogger<MqttPublisher>>(new CapturingPublisherLogger());

        var options = CreateOptions();
        options.Host = ""; // defensive direct-API seam: config validation keeps host non-empty
        services.AddMqttPublishing(options);

        using var provider = services.BuildServiceProvider();

        var publisher = provider.GetRequiredService<ISensorPublisher>();
        Assert.IsType<NullSensorPublisher>(publisher);
        Assert.False(publisher.IsEnabled);

        // No hosted service → no connection attempts, no error logs (stdout-only runs).
        Assert.Empty(provider.GetServices<IHostedService>());

        // Enqueue is a harmless no-op.
        publisher.Enqueue([Sensor("cpu-0.package_power0", 1.0)]);
    }

    [Fact]
    public void AddMqttPublishing_EnabledFalse_RegistersNoOpPublisherWithoutHostedService()
    {
        // Ticket #33: mqtt.enabled is the explicit off switch — even with a valid host
        // (and even a bogus ca_certificate path, which must NOT be validated at all when
        // disabled): no broker contact, no hosted service, no startup failure.
        var services = new ServiceCollection();
        services.AddSingleton<ILogger<MqttPublisher>>(new CapturingPublisherLogger());

        var options = CreateOptions();
        options.Enabled = false;
        options.CaCertificate = "/nonexistent/ca.pem";
        services.AddMqttPublishing(options);

        using var provider = services.BuildServiceProvider();

        var publisher = provider.GetRequiredService<ISensorPublisher>();
        Assert.IsType<NullSensorPublisher>(publisher);
        Assert.False(publisher.IsEnabled);
        Assert.Empty(provider.GetServices<IHostedService>());

        publisher.Enqueue([Sensor("cpu-0.package_power0", 1.0)]); // harmless no-op
    }

    [Fact]
    public void AddMqttPublishing_DefaultOptions_AreEnabled_BackwardCompatible()
    {
        // Ticket #33 backward compat: a config (or direct MqttOptions) without the new
        // enabled key keeps publishing exactly as before — host default "localhost" is
        // non-empty, enabled defaults to true, so the real publisher is registered.
        var services = new ServiceCollection();
        services.AddSingleton<ILogger<MqttPublisher>>(new CapturingPublisherLogger());
        services.AddMqttPublishing(new MqttOptions());

        using var provider = services.BuildServiceProvider();

        var publisher = provider.GetRequiredService<ISensorPublisher>();
        Assert.IsType<MqttPublisher>(publisher);
        Assert.True(publisher.IsEnabled);
        Assert.Single(provider.GetServices<IHostedService>());
    }

    [Fact]
    public void AddMqttPublishing_NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => ServiceCollectionExtensions.AddMqttPublishing(null!, CreateOptions()));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddMqttPublishing(null!));
    }
}
