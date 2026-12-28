using Cpt.Core.Sensors;

namespace Cpt.Core.Estimation;

/// <summary>
/// The outcome of one <see cref="PowerEstimator.Estimate"/> call (ticket #7): the
/// estimation sensor to inject (or <see langword="null"/> when no sensor should be
/// published) PLUS the diagnostics the host should report. Like the filter pipeline,
/// the estimator is pure — it never logs, never mutates its inputs — so everything it
/// observed travels back as data (<see cref="Diagnostics"/>), and the host owns the
/// logging policy (once per condition key per run).
/// </summary>
/// <param name="Sensor">
/// The <c>estimated_total_power</c> sensor (see <see cref="PowerEstimator"/>) ready
/// to be injected into the post-filter sensor set, or <see langword="null"/> when
/// the estimate must NOT be published this cycle: estimation disabled
/// (<c>estimation.enabled: false</c>), a topic-key collision with an existing
/// sensor, or a non-finite result. The host injects the sensor as a regular
/// <see cref="HardwareSensor"/> — the existing publisher + HA discovery machinery
/// handles it without further changes (Power type → unit W, device class
/// <c>power</c>, state class <c>measurement</c>).
/// </param>
/// <param name="Diagnostics">
/// Everything the estimator observed that the host should report (no power sensors,
/// invalid efficiency/fixed-watt values, topic-key collision, non-finite result).
/// Empty when the estimate passed through cleanly. The host logs each distinct
/// <see cref="EstimationDiagnostic.ConditionKey"/> at most once per run.
/// </param>
public sealed record EstimationResult(HardwareSensor? Sensor, IReadOnlyList<EstimationDiagnostic> Diagnostics);