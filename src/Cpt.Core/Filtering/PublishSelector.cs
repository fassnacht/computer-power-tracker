using Cpt.Core.Configuration;
using Cpt.Core.Sensors;

namespace Cpt.Core.Filtering;

/// <summary>
/// The publish-defaults gate (ticket #88): the pure, final selection between the cycle's
/// sensor set (post filter pipeline + overall injection) and everything downstream — the
/// stdout table, the per-sensor debug lines, the MQTT state publisher and the Home
/// Assistant discovery configs. It decides per sensor, by its <see cref="SensorKind"/> and
/// alias membership, whether it publishes:
/// <list type="bullet">
/// <item><description><see cref="SensorKind.Hardware"/> — published when the sensor is
/// ALIASED (its current key is in the <c>aliases</c> map) and <c>publish.aliases</c> is on
/// (the default), or when it is NOT aliased and <c>publish.hardware</c> is on (off by
/// default — the raw sensors are the opt-in set). The hardware toggle governs the RAW
/// sensors ONLY: an aliased sensor is decided by <c>publish.aliases</c> alone, so
/// <c>publish.hardware: true</c> never double-publishes the aliased ones.</description></item>
/// <item><description><see cref="SensorKind.Calculated"/> — published when
/// <c>publish.calculated</c> is on (the default; the formula's overall).</description></item>
/// <item><description><see cref="SensorKind.Estimated"/> — NEVER published as an
/// individual sensor (maintainer decision, Dec 29): the estimated values feed the formula
/// only. There is deliberately no config toggle for it (a future slice may add one).</description></item>
/// </list>
/// The gate is purely DOWNSTREAM: the filter pipeline, the plausibility guard and the
/// formula engine all see the PRE-gate sets (their contracts are unchanged — the engine's
/// input is the filtered-minus-duplicates set regardless of what publishes).
/// <para>
/// <b>Alias membership keys off the sensor's CURRENT key</b> (post
/// <c>sensor_filters.topic_key</c> override) — the same key view the formula resolver
/// (<see cref="SensorAliasResolver"/>) sees, so the two stages can never disagree about
/// what "aliased" means.
/// </para>
/// <para>
/// <b>Purity:</b> no logging, no mutation, deterministic; the same input yields the same
/// output (order preserved). An unknown future <see cref="SensorKind"/> fails CLOSED
/// (not published) — a publish decision CPT does not understand is never made on guesswork.
/// </para>
/// </summary>
public static class PublishSelector
{
    /// <summary>
    /// Selects the sensors from <paramref name="sensors"/> that the publish defaults let
    /// through, preserving the input order.
    /// </summary>
    /// <param name="sensors">
    /// The cycle's sensor set (post filter pipeline + overall injection); not mutated.
    /// </param>
    /// <param name="aliases">
    /// The <c>aliases</c> config map (sensor key → formula part); only its KEYS matter
    /// here (alias membership). Treated as read-only.
    /// </param>
    /// <param name="options">
    /// The <c>publish</c> config section; treated as read-only.
    /// </param>
    public static IReadOnlyList<HardwareSensor> Select(
        IReadOnlyList<HardwareSensor> sensors,
        IReadOnlyDictionary<string, string> aliases,
        PublishOptions options)
    {
        ArgumentNullException.ThrowIfNull(sensors);
        ArgumentNullException.ThrowIfNull(aliases);
        ArgumentNullException.ThrowIfNull(options);

        return sensors.Where(sensor => IsPublished(sensor, aliases, options)).ToList();
    }

    /// <summary>The per-sensor publish decision (see the class remarks for the rules).</summary>
    private static bool IsPublished(
        HardwareSensor sensor,
        IReadOnlyDictionary<string, string> aliases,
        PublishOptions options) => sensor.Kind switch
        {
            // Aliased: decided by publish.aliases ALONE (never double-published under
            // publish.hardware). Unaliased: decided by publish.hardware (off by default).
            SensorKind.Hardware => aliases.ContainsKey(sensor.Key) ? options.Aliases : options.Hardware,
            SensorKind.Calculated => options.Calculated,
            SensorKind.Estimated => false, // feeds the formula only — never an individual sensor
            _ => false, // defensive: an unknown future kind fails closed (no guessed publication)
        };
}
