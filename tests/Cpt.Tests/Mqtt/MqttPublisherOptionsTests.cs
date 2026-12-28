using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.Mqtt;
using Cpt.Tests.Sampling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Protocol;

namespace Cpt.Tests.Mqtt;

/// <summary>
/// Publisher configuration surface without a broker (ticket #4): the client options carry
/// the LWT/availability registration, credentials, TLS and QoS mapping from the <c>mqtt</c>
/// config; <see cref="ServiceCollectionExtensions.AddMqttPublishing"/> activates publishing
/// only when <c>mqtt.host</c> is set (no-op publisher otherwise — zero broker contact).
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
    public void ClientId_ComesFromConfig_WithDefensiveFallback()
    {
        Assert.Equal("custom-id", CreatePublisher(CreateOptions(clientId: "custom-id")).ClientOptions.ClientId);

        var empty = CreateOptions(clientId: "");
        Assert.Equal(MqttPublisher.DefaultClientId, CreatePublisher(empty).ClientOptions.ClientId);

        var whitespace = CreateOptions(clientId: "   ");
        Assert.Equal(MqttPublisher.DefaultClientId, CreatePublisher(whitespace).ClientOptions.ClientId);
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
        options.Host = ""; // disablement semantics: mqtt.host must be non-whitespace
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
    public void AddMqttPublishing_NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => ServiceCollectionExtensions.AddMqttPublishing(null!, CreateOptions()));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddMqttPublishing(null!));
    }
}
