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
/// (the formula engine lands in ticket #86; this ticket establishes the key grammar and
/// proves the publication contract with a test feed — no formula yet).</description></item>
/// <item><description><see cref="Estimated"/> — derived by the loss-model estimation
/// (ticket #7; the estimation sensor's kind tagging and the full type exposure across
/// logs/payload/HA land in ticket #88 — the PowerEstimator is deliberately untouched
/// here, so its sensor still carries the default <see cref="Hardware"/> until then).</description></item>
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
