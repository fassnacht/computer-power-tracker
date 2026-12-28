namespace Cpt.Core.Estimation;

/// <summary>
/// One observation of <see cref="PowerEstimator"/>: a condition the host should surface,
/// with a stable <see cref="ConditionKey"/> and a ready-to-log <see cref="Message"/> —
/// the <c>FilterDiagnostic</c> pattern (ticket #6) applied to the estimation (ticket #7):
/// the core stays pure (it never logs, it reports what it observed as data), and the
/// host decides whether/when a condition reaches the log — each distinct
/// <see cref="ConditionKey"/> at most ONCE PER RUN (a condition recurring across cycles
/// is the same condition, not a new one; the host suppresses repeats, the estimator
/// stays stateless).
/// <para>
/// <b>Severity:</b> every estimation diagnostic is Warning-severity today (all of them
/// are user-visible config/hardware conditions that degrade the estimate gracefully —
/// the <see cref="FilterDiagnosticLevel"/> enum exists because the filter ALSO emits
/// Debug-severity observations like dedup suppressions; estimation has none). If a
/// Debug-severity condition is ever added, mirror that enum here rather than overloading
/// the host-side logging.
/// </para>
/// </summary>
/// <param name="ConditionKey">Stable once-per-run identity of the condition (e.g.
/// <c>estimation:no-power-sensors</c>, <c>estimation:invalid-fixed-watts:ram</c>).
/// Never contains log-template placeholders beyond what the message already renders.</param>
/// <param name="Message">The rendered, log-ready message (config values like fixed-watt
/// components and efficiency numbers are echoed — they are not secrets; the estimator
/// never echoes raw YAML or credentials).</param>
public sealed record EstimationDiagnostic(string ConditionKey, string Message);