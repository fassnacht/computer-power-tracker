using Cpt.Collectors;
using Cpt.Core.Sensors;

namespace Cpt.Host;

/// <summary>
/// One sampling pass over all registered collectors: the merged sensor set plus the
/// diagnostics the <see cref="SamplingWorker"/> logs (ticket #14). Kept separate from the
/// loop so the merge/duplicate/failure logic is unit-testable without timers or logging.
/// </summary>
/// <param name="Sensors">
/// All sensors read in this pass, sorted by key (ordinal) for a stable output order
/// regardless of collector registration order — same ordering rule as <c>--list-sensors</c>.
/// </param>
/// <param name="DuplicateKeys">
/// Keys claimed by more than one collector (sorted, ordinal). Collectors own disjoint key
/// spaces (see <see cref="ISensorCollector"/>), so these indicate a registration bug; the
/// sensors themselves are kept in <paramref name="Sensors"/> and only warned about.
/// </param>
/// <param name="FailedCollectors">
/// Collectors whose <c>ReadAsync</c> threw in this pass; the pass continues with the others.
/// </param>
public sealed record SamplingOutcome
{
    /// <inheritdoc cref="SamplingOutcome"/>
    public required IReadOnlyList<HardwareSensor> Sensors { get; init; }

    /// <inheritdoc cref="SamplingOutcome"/>
    public required IReadOnlyList<string> DuplicateKeys { get; init; }

    /// <inheritdoc cref="SamplingOutcome"/>
    public required IReadOnlyList<CollectorFailure> FailedCollectors { get; init; }
}

/// <summary>A collector that threw while reading in one sampling pass.</summary>
/// <param name="Name">The collector's stable name (for the warning message).</param>
/// <param name="Message">The exception message (raw config/credential values never appear here).</param>
public sealed record CollectorFailure(string Name, string Message);

/// <summary>
/// Merges the output of all registered <see cref="ISensorCollector"/>s into one sampling
/// outcome (ticket #14). A collector throwing must never take down the loop: its failure is
/// recorded and the remaining collectors are still read.
/// </summary>
public static class SensorSampler
{
    /// <summary>
    /// Reads every collector once and merges the results: sensors sorted by key, duplicate
    /// keys detected (same guard as the <c>--list-sensors</c> path via
    /// <see cref="FindDuplicateKeys"/>) and per-collector failures collected.
    /// </summary>
    /// <param name="collectors">The registered collectors; read in registration order.</param>
    /// <param name="cancellationToken">
    /// Shutdown token. When it fires, in-flight reads are cancelled and
    /// <see cref="OperationCanceledException"/> is rethrown — shutdown is not a collector
    /// failure.
    /// </param>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was canceled (host shutdown), possibly from a
    /// collector aborting its read.
    /// </exception>
    public static async Task<SamplingOutcome> SampleOnceAsync(
        IEnumerable<ISensorCollector> collectors,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(collectors);

        var sensors = new List<HardwareSensor>();
        var failures = new List<CollectorFailure>();

        foreach (var collector in collectors)
        {
            try
            {
                sensors.AddRange(await collector.ReadAsync(cancellationToken).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Host shutdown cancelled the read — propagate, do not record a failure.
                throw;
            }
            catch (Exception ex)
            {
                // Resilience (ticket #14): one broken collector must not stop the loop;
                // warn (the caller logs) and continue with the others.
                failures.Add(new CollectorFailure(collector.Name, ex.Message));
            }
        }

        // Stable output order regardless of collector registration order (same rule as
        // the --list-sensors listing).
        sensors.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));

        return new SamplingOutcome
        {
            Sensors = sensors,
            DuplicateKeys = FindDuplicateKeys(sensors),
            FailedCollectors = failures,
        };
    }

    /// <summary>
    /// Returns the sensor keys claimed by more than one entry, sorted ordinally. Shared by
    /// the <c>--list-sensors</c> listing and the sampling loop so both apply the identical
    /// duplicate-key guard.
    /// </summary>
    public static IReadOnlyList<string> FindDuplicateKeys(IReadOnlyList<HardwareSensor> sensors)
    {
        ArgumentNullException.ThrowIfNull(sensors);

        return sensors
            .GroupBy(sensor => sensor.Key, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();
    }
}
