using Cpt.Core.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cpt.Mqtt;

/// <summary>
/// DI registration helpers for the MQTT publishing layer (ticket #4). The host calls
/// <see cref="AddMqttPublishing"/> once at startup; the sampling loop then resolves the
/// registered <see cref="ISensorPublisher"/> regardless of whether publishing is active.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the MQTT publishing layer.
    /// <para>
    /// <b>Enablement:</b> publishing is active iff <c>mqtt.host</c> is set (non-whitespace) —
    /// the only required connection field of the <c>mqtt</c> config section. When disabled,
    /// a no-op <see cref="ISensorPublisher"/> is registered instead: stdout-only/fake-hardware
    /// runs then never contact a broker (no connection attempts, no error logs).
    /// </para>
    /// <para>
    /// <b>Open question (reported, not fixed — the Core config schema is frozen for ticket #4):</b>
    /// the schema has no explicit <c>mqtt.enabled</c> flag and validates <c>mqtt.host</c> as
    /// non-empty, so the shipped default config (<c>host: localhost</c>) always publishes. A user
    /// who wants a pure stdout-only run cannot express that with the current schema.
    /// </para>
    /// </summary>
    public static IServiceCollection AddMqttPublishing(this IServiceCollection services, MqttOptions mqttOptions)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(mqttOptions);

        if (string.IsNullOrWhiteSpace(mqttOptions.Host))
        {
            // Disabled: no-op publisher, no hosted service, no broker contact.
            services.AddSingleton<ISensorPublisher, NullSensorPublisher>();
            return services;
        }

        // Enabled: one MqttPublisher instance serving as both the ISensorPublisher the
        // sampling loop enqueues to and the hosted service owning the broker lifecycle.
        // Factory registration (not ImplementationType activation): the MqttOptions come
        // from the already-loaded config passed to this method — they are NOT a DI-registered
        // service, and only ILogger is resolved from the container here.
        services.AddSingleton(sp => new MqttPublisher(mqttOptions, sp.GetRequiredService<ILogger<MqttPublisher>>()));
        services.AddSingleton<ISensorPublisher>(sp => sp.GetRequiredService<MqttPublisher>());
        services.AddHostedService(sp => sp.GetRequiredService<MqttPublisher>());
        return services;
    }
}
