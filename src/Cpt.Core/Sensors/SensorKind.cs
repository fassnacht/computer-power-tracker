namespace Cpt.Core.Sensors;

/// <summary>
/// The ORIGIN of a sensor reading — how the value came to be (ticket #84). Distinct from
/// <see cref="SensorType"/> (the physical QUANTITY — power-only since ticket #45): the kind
/// says whether the value was measured, derived by a formula, or derived by the loss-model
/// estimation. The three kinds are first-class (maintainer decision, Dec 29):
/// <list type="bullet">
/// <item><description><see cref="Hardware"/> — measured directly from hardware by a
/// collector (the default; every collector-produced sensor is hardware).</description></item>
/// <item><description><see cref="Calculated"/> — derived from other readings by a formula
/// (ticket #84 established the key grammar and the publication contract; the formula
/// engine landed in ticket #86 and is LIVE since ticket #87 — its overall is a
/// <see cref="Calculated"/> sensor).</description></item>
/// <item><description><see cref="Estimated"/> — derived by the loss-model estimation
/// (ticket #7). The sum-all estimator that carried it was RETIRED in ticket #87 (its
/// <c>motherboard-0.estimated_total_power</c> sensor is replaced by the formula
/// engine's <see cref="Calculated"/> overall), so NO producer carries this kind today;
/// the taxonomy's full exposure across logs/payload/HA — and the kind's future — land
/// in ticket #88.</description></item>
/// </list>
/// <b>Exposure (ticket #88):</b> the kind is model-level only in ticket #84 — nothing reads
/// it in the logs, the MQTT state payload or the Home Assistant discovery configs yet
/// (those keep their pre-#84 shapes); ticket #88 exposes the taxonomy (publish defaults +
/// the full type surface).
/// </summary>
public enum SensorKind
{
    /// <summary>Measured directly from hardware by a collector (the default kind).</summary>
    Hardware,

    /// <summary>Derived from other readings by a formula (ticket #86 — the formula engine).</summary>
    Calculated,

    /// <summary>Derived by the loss-model estimation (ticket #7; exposure lands in ticket #88).</summary>
    Estimated,
}
