namespace Cpt.Core.Filtering;

/// <summary>
/// Severity of a <see cref="FilterDiagnostic"/> — mapped by the host onto the logging
/// framework (Warning stays Warning; Debug stays Debug). The filter core never logs
/// itself (ticket #6: the pipeline is pure); it only reports what it observed, and the
/// host decides whether/when a condition reaches the log (once per condition key per
/// run — hardware varies per machine, but spamming every cycle is wrong).
/// </summary>
public enum FilterDiagnosticLevel
{
    /// <summary>
    /// A user-visible configuration problem that degrades gracefully (unknown or
    /// invalid override key/value, malformed glob, resolved topic-key collision):
    /// the pipeline falls back to sane behavior and continues — never fatal.
    /// </summary>
    Warning,

    /// <summary>
    /// Expected pipeline behavior worth inspecting but not a problem (e.g. a sensor
    /// suppressed by a default dedup rule): Debug-level detail only.
    /// </summary>
    Debug,
}

/// <summary>
/// One observation of <see cref="FilterService"/>: what happened, how it should be
/// taken, and a ready-to-log message. <paramref name="ConditionKey"/> is a stable
/// identifier the host uses to log each distinct condition at most once per run
/// (the repo's state-change/dedup logging pattern — see the collectors' DebugOnceLogger);
/// the same condition recurring in later cycles carries the same key and is suppressed
/// by the host, not by the filter (the filter stays stateless/pure).
/// </summary>
/// <param name="Level">How the host should log the condition.</param>
/// <param name="ConditionKey">Stable once-per-run identity of the condition (e.g.
/// <c>filter:override-key-unmatched:cpu-9.package_power0</c>). Never contains log-template
/// placeholders beyond what the message already renders.</param>
/// <param name="Message">The rendered, log-ready message (config values like sensor
/// keys and globs are echoed — they are not secrets; the filter never echoes raw
/// YAML or credentials).</param>
public sealed record FilterDiagnostic(FilterDiagnosticLevel Level, string ConditionKey, string Message);
