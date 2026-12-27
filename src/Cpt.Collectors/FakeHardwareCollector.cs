using Cpt.Core.Sensors;

namespace Cpt.Collectors;

/// <summary>
/// Deterministic fake-hardware collector for demos and tests (config
/// <c>collector.fake_hardware: true</c>). It always returns a fixed set of ~20 sensors
/// covering every <see cref="ComponentGroup"/> and every <see cref="SensorType"/>, including
/// edge cases (zero-valued fan/power sensors, a high-value GPU power sensor and a negative
/// cold-region temperature sensor).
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
/// this collector always returns its full set; filtering happens downstream.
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
        new(ComponentGroup.Cpu, "package_power0", SensorType.Power, 62.5, 8.0, "CPU Package Power"),
        new(ComponentGroup.Cpu, "core_power0", SensorType.Power, 48.0, 6.0, "CPU Core Power"),
        new(ComponentGroup.Cpu, "tmp0", SensorType.Temperature, 54.0, 4.0, "CPU Temperature"),
        // GPU (core_power is the deliberate high-value edge case)
        new(ComponentGroup.Gpu, "core_power", SensorType.Power, 285.0, 15.0, "GPU Core Power"),
        new(ComponentGroup.Gpu, "hotspot_temperature", SensorType.Temperature, 78.0, 5.0, "GPU Hotspot Temperature"),
        new(ComponentGroup.Gpu, "memory_temperature", SensorType.Temperature, 62.0, 4.0, "GPU Memory Temperature"),
        // Motherboard (tmp0 is the deliberate negative-value edge case: cold-region sensor)
        new(ComponentGroup.Motherboard, "tmp0", SensorType.Temperature, -12.0, 3.0, "Motherboard Temperature"),
        // Memory
        new(ComponentGroup.Memory, "temperature", SensorType.Temperature, 45.0, 3.0, "Memory Temperature"),
        // Storage (sata0_power is the deliberate zero-value edge case)
        new(ComponentGroup.Storage, "nvme0_temperature", SensorType.Temperature, 42.0, 4.0, "NVMe 0 Temperature"),
        new(ComponentGroup.Storage, "nvme0_power", SensorType.Power, 4.2, 1.0, "NVMe 0 Power"),
        new(ComponentGroup.Storage, "sata0_power", SensorType.Power, 0.0, 0.0, "SATA 0 Power"),
        // Fans (gpu_fan0 is the second deliberate zero-value edge case: fan stopped at idle)
        new(ComponentGroup.Fans, "cpu_fan0", SensorType.Fan, 1200.0, 150.0, "CPU Fan"),
        new(ComponentGroup.Fans, "chassis_fan0", SensorType.Fan, 850.0, 100.0, "Chassis Fan"),
        new(ComponentGroup.Fans, "gpu_fan0", SensorType.Fan, 0.0, 0.0, "GPU Fan"),
        // Voltages
        new(ComponentGroup.Voltages, "v12", SensorType.Voltage, 12.12, 0.06, "+12 V Rail"),
        new(ComponentGroup.Voltages, "v5", SensorType.Voltage, 5.08, 0.05, "+5 V Rail"),
        new(ComponentGroup.Voltages, "v3_3", SensorType.Voltage, 3.34, 0.03, "+3.3 V Rail"),
        new(ComponentGroup.Voltages, "vccin", SensorType.Voltage, 1.82, 0.02, "VCCIN"),
        new(ComponentGroup.Voltages, "cpu_core", SensorType.Voltage, 1.28, 0.04, "CPU Core Voltage"),
        // Generic system temperatures
        new(ComponentGroup.Temperatures, "tmp0", SensorType.Temperature, 29.0, 2.0, "System Temperature"),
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
    public Task<IReadOnlyList<HardwareSensor>> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var sensors = new List<HardwareSensor>(SensorTable.Length);
        lock (_randomLock)
        {
            foreach (var descriptor in SensorTable)
            {
                var value = descriptor.BaseValue + (_random.NextDouble() * 2.0 - 1.0) * descriptor.Jitter;
                if (descriptor.Type != SensorType.Temperature)
                {
                    // Power draw, fan speed and voltage cannot be negative; temperatures can
                    // (cold-region sensors), so only non-temperature values are clamped.
                    value = Math.Max(0.0, value);
                }

                sensors.Add(new HardwareSensor
                {
                    Key = SensorKeys.Build(descriptor.Component, 0, descriptor.Role),
                    Component = descriptor.Component,
                    Type = descriptor.Type,
                    Value = value,
                    Name = descriptor.Name,
                });
            }
        }

        return Task.FromResult<IReadOnlyList<HardwareSensor>>(sensors);
    }

    private sealed record FakeSensorDescriptor(
        ComponentGroup Component,
        string Role,
        SensorType Type,
        double BaseValue,
        double Jitter,
        string Name);
}
