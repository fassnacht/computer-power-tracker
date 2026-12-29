using Cpt.Core.Sensors;

namespace Cpt.Core.Filtering;

/// <summary>
/// The outcome of one <see cref="FilterService.Filter"/> call (ticket #6): the
/// filtered/transformed sensor set PLUS the diagnostics the host should report. The
/// pipeline is pure — it never logs, never mutates its inputs — so everything it
/// observed travels back as data (<see cref="Diagnostics"/>), and the host owns the
/// logging policy (once per condition key per run).
/// </summary>
/// <remarks>
/// <see cref="Sensors"/> preserves the input's relative order (the sampling loop feeds
/// the set sorted by key); filtering never reorders. The sensors are NEW instances —
/// overrides (name/topic_key) and the multiplier transform produce copies, the input
/// records are never mutated.
/// </remarks>
public sealed record FilterResult
{
    /// <summary>
    /// The sensors that survived the pipeline, in input order, with every override and
    /// transform applied: <c>enabled: false</c> sensors and pattern/toggle/dedup drops
    /// are absent, <c>name</c>/<c>topic_key</c> overrides are resolved into
    /// <see cref="HardwareSensor.Name"/>/<see cref="HardwareSensor.Key"/>, and the
    /// multiplier is folded into <see cref="HardwareSensor.Value"/> — downstream
    /// (state publishing, HA discovery, the Phase 5 power estimation, #7) sees exactly
    /// this set.
    /// </summary>
    public required IReadOnlyList<HardwareSensor> Sensors { get; init; }

    /// <summary>
    /// Everything the pipeline observed that the host should report (unknown/invalid
    /// override keys and values, malformed globs, topic-key collisions, dedup
    /// suppressions). Empty when the input passed through untouched. The host logs each
    /// distinct <see cref="FilterDiagnostic.ConditionKey"/> at most once per run.
    /// </summary>
    public required IReadOnlyList<FilterDiagnostic> Diagnostics { get; init; }
}
