using Cpt.Core.Configuration;

namespace Cpt.Core.Estimation;

/// <summary>
/// One formula part's decision from <see cref="FormulaEngine.Evaluate"/> (ticket #86):
/// what the part resolved to and — when it resolved — the value it contributed. Like
/// the resolver's <see cref="SensorAliasPartResolution"/>, this is pure data: the
/// engine never logs and never warns (the single warn-once channel is #87).
/// </summary>
/// <param name="Part">The fixed formula part name (one of <see cref="SensorAliases.KnownParts"/>).</param>
/// <param name="State">
/// The part's resolution state — the SAME vocabulary as the resolver (#85), so the
/// wiring switches on one enum across <c>--list-sensors</c>, the engine and #87's
/// warnings: <see cref="SensorAliasPartState.MappedPresent"/> (the part RESOLVED — the
/// ONE mapped sensor is present and its value contributed),
/// <see cref="SensorAliasPartState.MappedAbsent"/> (a key is mapped, but this machine
/// does not publish it) or <see cref="SensorAliasPartState.Unmapped"/> (no key is
/// mapped — what isn't mapped isn't used). The two unresolved states are exactly the
/// distinction #87's warn-once text must carry ("add an alias" vs "check
/// hardware/config").</param>
/// <param name="MappedKey">The sensor key mapped to the part, or <see langword="null"/>
/// when the part is unmapped. A mapped-but-ABSENT key is still named — #87's
/// "mapped key Y is absent on this machine" advice needs it.</param>
/// <param name="ValueWatts">
/// The mapped sensor's current value in watts — non-null ONLY for
/// <see cref="SensorAliasPartState.MappedPresent"/> parts. Unresolved parts carry
/// <see langword="null"/>: the engine never zero-fills and never fabricates (#53
/// discipline — a fabricated 0 W is worse than silence; an excluded optional
/// part's "contributes 0 W" is a SUM decision (#116), not a value on the
/// decision).</param>
/// <param name="Excluded">
/// Ticket #116 (cpu-gated overall): <see langword="true"/> when the part is
/// OPTIONAL (not one of <see cref="SensorAliases.RequiredParts"/>) and did not
/// resolve — it is EXCLUDED from the measured sum (contributes 0 W) and does not
/// block the overall. <see langword="false"/> for resolved parts and for
/// unresolved REQUIRED parts (<c>cpu_power</c>): their unresolved state blocks the
/// whole estimate (<see cref="FormulaEngineResult.OverallWatts"/> is then
/// <see langword="null"/>).</param>
public sealed record FormulaPartDecision(string Part, SensorAliasPartState State, string? MappedKey, double? ValueWatts, bool Excluded);

/// <summary>
/// The outcome of one <see cref="FormulaEngine.Evaluate"/> call (ticket #86): the
/// overall estimate (or <see langword="null"/> when no overall value may be produced)
/// PLUS the per-part decisions. Pure data — the engine never logs and never warns
/// (the single warn-once channel is #87, which turns the decisions into advice).
/// </summary>
/// <param name="OverallWatts">
/// The formula's result in watts at full precision (the engine never rounds —
/// rounding once at the display layer is the established posture), or
/// <see langword="null"/> when no overall value may be produced: estimation disabled
/// (<c>estimation.enabled: false</c>), or a REQUIRED part unresolved — no-mapping or
/// mapped-but-absent (#116 cpu gating: <c>cpu_power</c> is mandatory, a total
/// without it would be fabricated, #53 discipline). An unresolved OPTIONAL part
/// never blocks: it is EXCLUDED from the measured sum (contributes 0 W — its
/// decision carries <see cref="FormulaPartDecision.Excluded"/>). Consumers publish
/// the value as-is; <see langword="null"/> means publish NOTHING (no zero-fill, no
/// fallback estimate).</param>
/// <param name="Decisions">
/// One decision per resolution row, in the resolver's order (<see cref="SensorAliases.KnownParts"/>
/// order via <see cref="SensorAliasResolver.Resolve"/> — deterministic). Resolved
/// parts carry their contributed value; unresolved parts carry the state that
/// distinguishes no-mapping from mapped-but-absent PLUS #116's required/optional
/// distinction (<see cref="FormulaPartDecision.Excluded"/>: excluded optional part
/// vs blocking required part). EMPTY when the estimate is
/// disabled — a decision, not a condition to warn about (#7's switch posture; empty
/// decisions keep the wiring from warning about parts while the engine is off).</param>
public sealed record FormulaEngineResult(double? OverallWatts, IReadOnlyList<FormulaPartDecision> Decisions);
