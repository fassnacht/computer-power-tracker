using Cpt.Core.Configuration;
using Cpt.Mqtt;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cpt.HomeAssistant;

/// <summary>
/// DI registration helper for the Home Assistant discovery layer (ticket #5). The host
/// calls <see cref="AddHomeAssistantDiscovery"/> right after
/// <c>AddMqttPublishing</c> and before the sampling worker registration.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Home Assistant MQTT discovery layer (ticket #5): retained discovery
    /// configs for every published sensor, re-published on every (re)connect.
    /// <para>
    /// <b>Enablement:</b> discovery mirrors the publishing enablement — active iff
    /// <c>mqtt.enabled</c> is true (the default) and <c>mqtt.host</c> is set (the same
    /// condition <c>AddMqttPublishing</c> uses for the real publisher). There is no
    /// separate flag: the ticket's contract is "for each PUBLISHED sensor" — a disabled
    /// publisher publishes nothing, so there is nothing to discover (a kill switch can be
    /// a future ask).
    /// </para>
    /// <para>
    /// <b>Ordering:</b> must be called AFTER <c>AddMqttPublishing</c> — the discovery
    /// publisher rides the MQTT publisher's connection and lifecycle seams and needs its
    /// registration (fail-fast <see cref="InvalidOperationException"/> otherwise). In the
    /// host, register it BEFORE the sampling worker so hosted services stop in the right
    /// order (sampling stops enqueuing first, then discovery, then the publisher winds
    /// down — registration order is start order, reverse is stop order).
    /// </para>
    /// </summary>
    public static IServiceCollection AddHomeAssistantDiscovery(this IServiceCollection services, AppOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        // Disabled publishing → nothing is published → nothing to discover (ticket #5:
        // discovery mirrors the publishing enablement, no separate flag).
        if (!options.Mqtt.Enabled || string.IsNullOrWhiteSpace(options.Mqtt.Host))
        {
            return services;
        }

        if (!services.Any(descriptor => descriptor.ServiceType == typeof(MqttPublisher)))
        {
            throw new InvalidOperationException(
                "AddHomeAssistantDiscovery must be called after AddMqttPublishing — Home Assistant discovery " +
                "rides the MQTT publisher's connection and lifecycle seams.");
        }

        // Factory registration (same pattern as AddMqttPublishing): the config sections
        // come from the already-loaded AppOptions passed to this method — they are NOT a
        // DI-registered service; only MqttPublisher and ILogger are resolved from the
        // container. The publisher is constructed (and wires its seams) when the host
        // starts — before ANY hosted service starts, so the subscriptions are in place
        // before the first connect.
        services.AddSingleton(sp => new HaDiscoveryPublisher(
            sp.GetRequiredService<MqttPublisher>(),
            options.Mqtt,
            options.Collector,
            sp.GetRequiredService<ILogger<HaDiscoveryPublisher>>()));
        services.AddHostedService(sp => sp.GetRequiredService<HaDiscoveryPublisher>());
        return services;
    }
}