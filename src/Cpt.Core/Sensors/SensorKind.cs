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
/// estimated values feed the formula only — they are never published as individual
/// sensors (Dec 29 maintainer decision; #88's publish gate fails the kind closed, and
/// there is deliberately no publish toggle for it).</description></item>
/// </list>
/// <b>Exposure (ticket #88 — processed):</b> the kind was model-level in ticket #84;
/// #88 exposes the taxonomy across the user-facing surfaces — the aligned table and the
/// <c>--list-sensors</c> output (KIND column), the per-sensor debug lines, the MQTT state
/// payload (<c>kind</c> field) and the Home Assistant discovery configs (<c>kind</c>
/// attribute) — and makes "what gets published" an explicit defaulted config surface
/// (<c>publish</c>: <c>hardware</c>/<c>aliases</c>/<c>calculated</c>; see
/// <c>PublishOptions</c>/<c>PublishSelector</c>).
/// </summary>
public enum SensorKind
{
    /// <summary>Measured directly from hardware by a collector (the default kind).</summary>
    Hardware,

    /// <summary>Derived from other readings by a formula (ticket #86 — the formula engine).</summary>
    Calculated,

    /// <summary>Derived by the loss-model estimation (ticket #7; feeds the formula only —
    /// never published as an individual sensor; no producer carries it since #87).</summary>
    Estimated,
}
