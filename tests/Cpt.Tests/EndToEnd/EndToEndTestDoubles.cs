using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cpt.Collectors;
using Cpt.Core.Sensors;
using Cpt.Host;
using Cpt.Tests.Mqtt;
using Microsoft.Extensions.Logging;

namespace Cpt.Tests.EndToEnd;

/// <summary>
/// The fake-hardware source of the end-to-end suite (ticket #8): the REAL
/// <see cref="FakeHardwareCollector"/> (fixed seed — reproducible value sequence) wrapped
/// with two deterministic fault knobs so the whole pipeline can be exercised without real
/// hardware OR a flaky schedule:
/// <list type="bullet">
/// <item><description><see cref="FailReads"/> — the collector throws on every read
/// (simulated hardware outage). The sampling loop records the failure and hands the cycle
/// on as an INCOMPLETE <see cref="Cpt.Mqtt.SensorBatch"/> (ticket #42): discovery absence
/// counting freezes, entity removal is suppressed while the collector is failing.</description></item>
/// <item><description><see cref="SuppressKeys"/> — the named sensors disappear from
/// successful reads (simulated hardware removal): with collection COMPLETE the absence
/// counting resumes and the 2-cycle grace window eventually removes the entity.</description></item>
/// </list>
/// <see cref="ReadCount"/> counts ATTEMPTED reads (incremented before the failure check) —
/// the cycle-count-driven signal the tests wait on, in the same shape as the sampling
/// tests' <c>StubSensorCollector.ReadCount</c>.
/// </summary>
internal sealed class OutageInjectingFakeCollector : ISensorCollector
{
    private readonly FakeHardwareCollector _inner = new(FakeHardwareCollector.DefaultSeed);
    private readonly Lock _gate = new();
    private readonly HashSet<string> _suppressedKeys = new(StringComparer.Ordinal);
    private int _readCount;
    private bool _failReads;

    /// <summary>The stable collector name — the REAL fake collector's (the warning + the
    /// batch provenance carry the same identity the production fake would).</summary>
    public string Name => FakeHardwareCollector.CollectorName;

    /// <summary>How many reads were attempted (thread-safe) — the cycle-count signal.</summary>
    public int ReadCount => Volatile.Read(ref _readCount);

    /// <summary>Throws the fault injection on/off (every read fails while on).</summary>
    public void FailReads(bool fail) => Volatile.Write(ref _failReads, fail);

    /// <summary>Makes the named sensors disappear from successful reads (simulated removal).</summary>
    public void SuppressKeys(params string[] keys)
    {
        lock (_gate)
        {
            foreach (var key in keys)
            {
                _suppressedKeys.Add(key);
            }
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<HardwareSensor>> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _readCount);

        if (Volatile.Read(ref _failReads))
        {
            // A stable, recognizable outage message: the sampling loop's warning (ticket
            // #19 dedup gate) and the batch provenance key off (name, message).
            throw new IOException("simulated collector outage (end-to-end test)");
        }

        var sensors = await _inner.ReadAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            if (_suppressedKeys.Count > 0)
            {
                sensors = [.. sensors.Where(sensor => !_suppressedKeys.Contains(sensor.Key))];
            }
        }

        return sensors;
    }
}

/// <summary>
/// The calculated test feed of the end-to-end suite (ticket #84): a fake/test source that
/// produces ONE calculated sensor — <c>calculated.system.overall</c> — every cycle, so the
/// calculated key contract (state topics + HA discovery, the new key grammar) can be proven
/// through the FULL publication path independently of the formula engine's live values.
/// This is the ticket's "test feed": the sensor flows through the real pipeline (sampler →
/// filter → publisher → discovery) exactly like a hardware sensor; its VALUE is a fixed
/// constant (no jitter — the contract proof needs determinism, not telemetry realism) and
/// its <see cref="SensorKind"/> is <see cref="SensorKind.Calculated"/> (model-level until
/// #88 exposes the kind across logs/payload/HA). The engine is LIVE since #87 but DISABLED
/// in the feed scenario — see <see cref="EndToEndPipeline.StartAsync"/>.
/// <para>
/// <b>Fixture-level choices (test code, not product contract):</b>
/// <list type="bullet">
/// <item><description><see cref="ComponentGroup.Motherboard"/> — the sensor model requires a
/// component group and the payload/table consumers require a real one; Motherboard is the
/// established home of system-wide DERIVED readings (the same choice the live engine's
/// overall documents — <see cref="SamplingWorker"/>). The KEY stays the calculated grammar
/// (<c>calculated.system.overall</c> — no component in it); the reshaping of the payload's
/// component surface is #88 territory.</description></item>
/// <item><description>The display name carries NO dedup D1 marker ("cpu"/"core"/"package") —
/// a Motherboard-group sensor with such a name would be suppressed by rule D1 when a CPU
/// power source is present (pinned by FilterServiceTests). The live calculated sensor
/// (#87's overall) weighs the same when naming.</description></item>
/// </list>
/// </summary>
internal sealed class CalculatedTestFeedCollector : ISensorCollector
{
    /// <summary>Stable collector name (the feed never fails in the suite — the name stays
    /// out of the log assertions; it exists for the batch provenance contract).</summary>
    public const string CollectorName = "calculated-test-feed";

    /// <summary>The sensor's fixed value (W) — deterministic, recognizable, jitter-free.</summary>
    public const double OverallValue = 42.0;

    /// <summary>The sensor's display name (D1-marker-free — see the class remarks).</summary>
    public const string OverallName = "System Overall Power";

    /// <summary>
    /// The sensor's key — <c>calculated.system.overall</c>, built through the production
    /// grammar (<see cref="SensorKeys.BuildCalculated"/>, the same call the live engine's
    /// wiring uses — <see cref="SamplingWorker"/>), never a hand-typed literal.
    /// </summary>
    public static readonly string OverallKey = SensorKeys.BuildCalculated("system", "overall");

    /// <inheritdoc />
    public string Name => CollectorName;

    /// <inheritdoc />
    public Task<IReadOnlyList<HardwareSensor>> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult<IReadOnlyList<HardwareSensor>>(
        [
            new HardwareSensor
            {
                Key = OverallKey,
                Component = ComponentGroup.Motherboard, // see the class remarks — fixture choice
                Type = SensorType.Power,
                Kind = SensorKind.Calculated,
                Value = OverallValue,
                Name = OverallName,
            },
        ]);
    }
}

/// <summary>
/// Captures every log event of the end-to-end host (all categories) into a list — the E2E
/// analogue of the sampling tests' <c>CapturingLogger</c>, but provider-based so it covers
/// the WHOLE hosted pipeline (the sampling loop's cycle warnings are the user-facing
/// outage signal the suite asserts on). Filtering is NOT simulated (level filtering lives
/// in the Serilog pipeline — see <c>LoggingSetupTests</c>).
/// </summary>
internal sealed class EndToEndLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<Entry> _entries = new();

    /// <summary>One captured log event (snapshot, in emission order).</summary>
    public IReadOnlyList<Entry> Entries => [.. _entries];

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new ProviderLogger(categoryName, this);

    /// <inheritdoc />
    public void Dispose()
    {
        // Nothing to dispose — the queue is process-local test state.
    }

    /// <summary>One captured log event.</summary>
    internal sealed record Entry(string Category, LogLevel Level, string Message);

    private sealed class ProviderLogger(string category, EndToEndLoggerProvider owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner._entries.Enqueue(new Entry(category, logLevel, formatter(state, exception)));
    }
}

/// <summary>
/// One captured sensor state message, decoded (ticket #4 payload contract:
/// <c>value</c>/<c>unit</c>/<c>type</c>/<c>kind</c>/<c>name</c>/<c>component</c>/<c>timestamp</c>
/// — <c>kind</c> is the origin taxonomy since #88).
/// </summary>
/// <param name="Topic">The full state topic the message arrived on.</param>
internal sealed record StateSample(string Topic, double Value, string Unit, string Type, string Kind, string Name, string Component, DateTimeOffset Timestamp)
{
    private static readonly JsonSerializerOptions PayloadOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Decodes one captured state message; throws a descriptive error on a malformed payload.</summary>
    public static StateSample FromCaptured(CapturedMessage message)
    {
        var payload = JsonSerializer.Deserialize<PayloadModel>(message.Payload, PayloadOptions)
            ?? throw new InvalidDataException($"The state payload of '{message.Topic}' is empty.");

        return new StateSample(message.Topic, payload.Value, payload.Unit, payload.Type, payload.Kind, payload.Name, payload.Component, payload.Timestamp);
    }

    private sealed record PayloadModel(double Value, string Unit, string Type, string Kind, string Name, string Component, DateTimeOffset Timestamp);
}

/// <summary>
/// Decoding + cycle grouping for the captured state messages: every sensor of ONE sampling
/// cycle is enqueued with the SAME timestamp (the payload contract —
/// <c>MqttPublisher.Enqueue</c> stamps one timestamp per hand-off), so grouping the
/// captured states by timestamp reconstructs the cycles broker-side — the E2E's
/// cycle-count-driven observation signal (a "complete" cycle group is one whose sensor
/// count matches the cycle's published set).
/// </summary>
internal static class CapturedStateSamples
{
    /// <summary>All captured state messages, decoded (arrival order).</summary>
    public static IReadOnlyList<StateSample> Parse(IReadOnlyList<CapturedMessage> capturedStates) =>
        [.. capturedStates.Select(StateSample.FromCaptured)];

    /// <summary>The captured states grouped by their shared cycle timestamp (first-seen order).</summary>
    public static IReadOnlyList<IReadOnlyList<StateSample>> GroupByCycle(IReadOnlyList<CapturedMessage> capturedStates) =>
        [.. Parse(capturedStates).GroupBy(sample => sample.Timestamp).Select(group => (IReadOnlyList<StateSample>)group.ToList())];
}

/// <summary>
/// Decoding for the Home Assistant discovery config payloads (ticket #5 shape — the
/// snake_case keys follow the HA MQTT discovery specification; <c>kind</c> is the
/// CPT-specific extension attribute since #88 — HA ignores unknown discovery keys):
/// the E2E asserts the contract broker-side (the configs actually published), not just
/// at the builder.
/// </summary>
internal sealed record DiscoveryConfigPayload(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("unique_id")] string UniqueId,
    [property: JsonPropertyName("state_topic")] string StateTopic,
    [property: JsonPropertyName("value_template")] string ValueTemplate,
    [property: JsonPropertyName("unit_of_measurement")] string UnitOfMeasurement,
    [property: JsonPropertyName("device_class")] string? DeviceClass,
    [property: JsonPropertyName("state_class")] string StateClass,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("availability_topic")] string AvailabilityTopic,
    [property: JsonPropertyName("expire_after")] int ExpireAfter,
    [property: JsonPropertyName("origin")] DiscoveryOriginPayload Origin,
    [property: JsonPropertyName("device")] DiscoveryDevicePayload Device)
{
    /// <summary>Decodes one captured discovery config payload.</summary>
    public static DiscoveryConfigPayload FromCaptured(CapturedMessage message) =>
        JsonSerializer.Deserialize<DiscoveryConfigPayload>(message.Payload)
            ?? throw new InvalidDataException($"The discovery payload of '{message.Topic}' is empty.");
}

/// <summary>The discovery config's <c>origin</c> block.</summary>
internal sealed record DiscoveryOriginPayload(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("sw_version")] string SwVersion,
    [property: JsonPropertyName("support_url")] string? SupportUrl);

/// <summary>The discovery config's <c>device</c> block.</summary>
internal sealed record DiscoveryDevicePayload(
    [property: JsonPropertyName("identifiers")] string[] Identifiers,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("manufacturer")] string Manufacturer,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("sw_version")] string SwVersion);
