using Cpt.Core.Sensors;

namespace Cpt.Mqtt;

/// <summary>
/// One sampling cycle's sensor batch plus its collection-completeness context (ticket #42):
/// the merged sensor set AND the names of the collectors that failed to read in this cycle.
/// <para>
/// <b>Why the batch carries provenance:</b> the batch-observer seam
/// (<see cref="MqttPublisher.AddSensorBatchObserver"/>) and the publisher hand-off
/// (<see cref="ISensorPublisher.Enqueue(SensorBatch)"/>) previously conveyed the merged
/// sensor list alone — a consumer could see a sensor MISSING from a cycle but not tell
/// whether it had genuinely vanished (hardware change, component toggled off) or merely
/// was not reported because its COLLECTOR failed (transient sysfs permission problem,
/// tool unavailable, monitor hiccup). The sampling loop knows the failures
/// (<c>SamplingOutcome.FailedCollectors</c>) and conveys them here, so downstream consumers
/// can act on the distinction: the Home Assistant discovery layer suppresses its
/// absence counting (ghost-entity removal) while a collector is failing, instead of
/// removing every entity of a failing collector and destroying HA history.
/// </para>
/// <para>
/// The names are diagnostic provenance only — the per-cycle failure WARNING stays the
/// host's job (the sampling loop logs every failed collector every cycle); this record
/// exists so consumers can suppress absence-driven side effects during incomplete cycles.
/// </para>
/// </summary>
/// <param name="Sensors">
/// The cycle's sensors — the same contract as
/// <see cref="ISensorPublisher.Enqueue(IReadOnlyList{HardwareSensor})"/>: filtered,
/// duplicate-key-guarded, ready for publishing/tracking.
/// </param>
/// <param name="FailedCollectorNames">
/// The stable names of the collectors that failed to read in this cycle, in read order
/// (empty = collection complete). The collector's stable name per
/// <c>ISensorCollector.Name</c> — never part of sensor keys.
/// </param>
public sealed record SensorBatch(IReadOnlyList<HardwareSensor> Sensors, IReadOnlyList<string> FailedCollectorNames)
{
    /// <summary>
    /// <c>true</c> when no collector failed this cycle. Absence evidence is only
    /// trustworthy on complete cycles — a sensor missing from an incomplete cycle may
    /// simply belong to a collector that failed to report it.
    /// </summary>
    public bool IsCollectionComplete => FailedCollectorNames.Count == 0;
}
