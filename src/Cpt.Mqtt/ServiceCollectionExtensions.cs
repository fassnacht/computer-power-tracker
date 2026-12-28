using Cpt.Core.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cpt.Mqtt;

/// <summary>
/// DI registration helpers for the MQTT publishing layer (ticket #4, enablement ticket #33).
/// The host calls <see cref="AddMqttPublishing"/> once at startup; the sampling loop then
/// resolves the registered <see cref="ISensorPublisher"/> regardless of whether publishing
/// is active.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the MQTT publishing layer.
    /// <para>
    /// <b>Enablement (ticket #33):</b> publishing is active iff <c>mqtt.enabled</c> is
    /// <c>true</c> (the default — a config without the key keeps publishing exactly as
    /// before) and <c>mqtt.host</c> is set. <c>enabled: false</c> is the explicit off
    /// switch: a no-op <see cref="ISensorPublisher"/> is registered instead — no hosted
    /// service, no connection attempts, no TLS/CA validation, no credential handling
    /// (stdout-only/fake-hardware runs never contact a broker). <c>mqtt.host</c> itself
    /// stays validated non-empty by the config loader even when disabled (an empty host
    /// is a typo in every mode); the whitespace check below is the defensive seam for
    /// direct API use, where config validation does not run.
    /// </para>
    /// </summary>
    public static IServiceCollection AddMqttPublishing(this IServiceCollection services, MqttOptions mqttOptions)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(mqttOptions);

        if (!mqttOptions.Enabled || string.IsNullOrWhiteSpace(mqttOptions.Host))
        {
            // Disabled (mqtt.enabled: false, or — direct API use only — an empty host):
            // no-op publisher, no hosted service, no broker contact.
            services.AddSingleton<ISensorPublisher, NullSensorPublisher>();
            return services;
        }

        // Enabled: one MqttPublisher instance serving as both the ISensorPublisher the
        // sampling loop enqueues to and the hosted service owning the broker lifecycle.
        // Factory registration (not ImplementationType activation): the MqttOptions come
        // from the already-loaded config passed to this method — they are NOT a DI-registered
        // service, and only ILogger is resolved from the container here. Note that the
        // publisher's constructor runs at host startup (hosted-service resolution) — a
        // misconfigured mqtt.ca_certificate (ticket #33) fails startup there, loudly.
        services.AddSingleton(sp => new MqttPublisher(mqttOptions, sp.GetRequiredService<ILogger<MqttPublisher>>()));
        services.AddSingleton<ISensorPublisher>(sp => sp.GetRequiredService<MqttPublisher>());
        services.AddHostedService(sp => sp.GetRequiredService<MqttPublisher>());
        return services;
    }
}
