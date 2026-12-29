using Cpt.Core.Sensors;

namespace Cpt.Collectors;

/// <summary>
/// Deterministic fake-hardware collector for demos and tests (config
/// <c>collector.fake_hardware: true</c>). It always returns a fixed set of power sensors —
/// the product is POWER telemetry (ticket #45), so the fake mirrors the real product:
/// non-power fake sensors (temperature/fan/voltage) were removed with the cut. The set
/// covers the power-bearing component groups (cpu, gpu, storage, system — #118) and keeps
/// the edge cases that exercise the downstream formatting/pipeline: a zero-valued power
/// sensor (inactive port) and a high-value GPU power sensor.
/// <para>
/// <b>Value policy:</b> each sensor has a fixed base value and a jitter amplitude. Every read
/// jitters each value uniformly within ±jitter around its base, drawn from a seeded
/// <see cref="Random"/>: the default constructor uses <see cref="DefaultSeed"/>, so the
/// sequence of values is reproducible for a given seed — same seed → same values on the same
/// .NET runtime (per the official docs, seeded <see cref="Random"/> sequences are only
/// guaranteed stable within a runtime, not across runtimes/platforms), while consecutive
/// reads still vary slightly like real hardware. Tests and demos can therefore rely on exact
/// values by passing an explicit seed.
/// </para>
/// <para>
/// <b>Thread safety:</b> <see cref="ReadAsync"/> guards the RNG with a lock, so concurrent
/// reads are safe; the value <i>sequence</i> is then defined by the seed and the call order
/// of reads, not by thread interleaving.
/// </para>
/// <para>
/// Component toggles and sensor filters (ticket #6) are deliberately NOT applied here —
/// this collector always returns its full set; filtering happens downstream. Note: the fake
/// emits no motherboard power channels, so the default dedup rule D1 (CPU power: RAPL
/// preferred over motherboard channels) never fires on fake hardware — the rule itself is
/// covered by the filter pipeline's unit tests. The #118 system sensor (system-0.system_power)
/// is a simulated whole-system draw (a demo constant, NOT a physical claim — the fake set's
/// values were never physically coherent to begin with, e.g. the 285 W GPU edge case).
/// </para>
/// </summary>
public sealed class FakeHardwareCollector : ISensorCollector
{
    /// <summary>Stable collector name.</summary>
    public const string CollectorName = "fake";

    /// <summary>Default RNG seed; makes the value sequence reproducible out of the box.</summary>
    public const int DefaultSeed = 20260101;

    private static readonly FakeSensorDescriptor[] SensorTable =
    [
        // CPU
        new(ComponentGroup.Cpu, "package_power0", 62.5, 8.0, "CPU Package Power"),
        new(ComponentGroup.Cpu, "core_power0", 48.0, 6.0, "CPU Core Power"),
        // GPU (core_power is the deliberate high-value edge case)
        new(ComponentGroup.Gpu, "core_power", 285.0, 15.0, "GPU Core Power"),
        // Storage (sata0_power is the deliberate zero-value edge case: inactive port)
        new(ComponentGroup.Storage, "nvme0_power", 4.2, 1.0, "NVMe 0 Power"),
        new(ComponentGroup.Storage, "sata0_power", 0.0, 0.0, "SATA 0 Power"),
        // System (ticket #118: the whole-system power sensor — the fake simulates it so the
        // new component group flows through filtering/publishing/discovery like any other)
        new(ComponentGroup.System, "system_power", 45.0, 5.0, "System Power"),
    ];

    private readonly Random _random;
    private readonly object _randomLock = new();

    /// <summary>Creates the collector with the default seed (reproducible value sequence).</summary>
    public FakeHardwareCollector()
        : this(DefaultSeed)
    {
    }

    /// <summary>Creates the collector with an explicit RNG seed (reproducible value sequence).</summary>
    public FakeHardwareCollector(int seed)
    {
        _random = new Random(seed);
    }

    /// <summary>Creates the collector with a caller-provided RNG (e.g. for advanced tests).</summary>
    public FakeHardwareCollector(Random random)
    {
        ArgumentNullException.ThrowIfNull(random);
        _random = random;
    }

    /// <inheritdoc />
    public string Name => CollectorName;

    /// <inheritdoc />
    public Task<IReadOnlyList<SensorSample>> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var sensors = new List<SensorSample>(SensorTable.Length);
        lock (_randomLock)
        {
            foreach (var descriptor in SensorTable)
            {
                // Power draw cannot be negative: clamp the jittered value at zero. (The
                // pre-#45 fake also emitted negative cold-region temperatures; with the
                // power-only cut every sensor is power and clamped.)
                var value = Math.Max(0.0, descriptor.BaseValue + (_random.NextDouble() * 2.0 - 1.0) * descriptor.Jitter);

                sensors.Add(new SensorSample
                {
                    Key = SensorKeys.Build(descriptor.Component, 0, descriptor.Role),
                    Component = descriptor.Component,
                    Type = SensorType.Power,
                    Value = value,
                    Name = descriptor.Name,
                });
            }
        }

        return Task.FromResult<IReadOnlyList<SensorSample>>(sensors);
    }

    private sealed record FakeSensorDescriptor(
        ComponentGroup Component,
        string Role,
        double BaseValue,
        double Jitter,
        string Name);
}
