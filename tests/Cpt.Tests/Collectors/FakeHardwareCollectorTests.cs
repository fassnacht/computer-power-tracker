using Cpt.Collectors;
using Cpt.Core.Sensors;

namespace Cpt.Tests.Collectors;

/// <summary>
/// Fake-hardware collector (ticket #2): fixed sensor set covering all component groups and
/// sensor types, keys following the normalization scheme, sane values, reproducible jitter.
/// </summary>
public class FakeHardwareCollectorTests
{
    private static async Task<IReadOnlyList<HardwareSensor>> ReadAllAsync(FakeHardwareCollector collector, int reads = 1)
    {
        var all = new List<HardwareSensor>();
        for (var i = 0; i < reads; i++)
        {
            all.AddRange(await collector.ReadAsync());
        }

        return all;
    }

    [Fact]
    public void Name_IsFake()
    {
        Assert.Equal("fake", new FakeHardwareCollector().Name);
    }

    [Fact]
    public async Task ReadAsync_ReturnsTheFullFixedSensorSet()
    {
        var sensors = await new FakeHardwareCollector().ReadAsync();

        // The sensor table is fixed; pin the exact count so accidental additions/removals
        // are noticed (n2: exact assert, not a boundary range).
        Assert.Equal(20, sensors.Count);
    }

    [Fact]
    public async Task ReadAsync_CoversAllComponentGroups()
    {
        var sensors = await new FakeHardwareCollector().ReadAsync();

        var groups = sensors.Select(s => s.Component).Distinct().ToList();
        Assert.Equal(ComponentGroupExtensions.All.Count, groups.Count);
        foreach (var group in ComponentGroupExtensions.All)
        {
            Assert.Contains(group, groups);
        }
    }

    [Fact]
    public async Task ReadAsync_CoversAllSensorTypes()
    {
        var sensors = await new FakeHardwareCollector().ReadAsync();

        var types = sensors.Select(s => s.Type).Distinct().ToList();
        Assert.Equal(Enum.GetValues<SensorType>().Length, types.Count);
        foreach (var type in Enum.GetValues<SensorType>())
        {
            Assert.Contains(type, types);
        }
    }

    [Fact]
    public async Task ReadAsync_KeysFollowNormalizationScheme_AreUniqueAndMatchComponent()
    {
        var sensors = await new FakeHardwareCollector().ReadAsync();

        Assert.Equal(sensors.Count, sensors.Select(s => s.Key).Distinct(StringComparer.Ordinal).Count());
        foreach (var sensor in sensors)
        {
            Assert.Matches("^[a-z0-9]+-[0-9]+\\.[a-z0-9_]+$", sensor.Key);
            Assert.DoesNotContain('#', sensor.Key);
            Assert.DoesNotContain('/', sensor.Key);
            Assert.StartsWith(sensor.Component.ToKey() + "-0.", sensor.Key, StringComparison.Ordinal);
            Assert.Equal(sensor.Key, SensorKeys.Build(sensor.Component, 0, sensor.Key.Split('.')[1]));
        }
    }

    [Fact]
    public async Task ReadAsync_ValuesAreSane_ForTheirType()
    {
        var sensors = await new FakeHardwareCollector().ReadAsync();

        foreach (var sensor in sensors)
        {
            Assert.False(double.IsNaN(sensor.Value));
            Assert.False(double.IsInfinity(sensor.Value));

            if (sensor.Type == SensorType.Temperature)
            {
                // Temperatures may go negative (cold-region sensors); bound them loosely.
                Assert.InRange(sensor.Value, -40.0, 120.0);
            }
            else
            {
                // Power draw, fan speed and voltage cannot be negative.
                Assert.True(sensor.Value >= 0.0, $"{sensor.Key} is negative: {sensor.Value}");

                var upperBound = sensor.Type switch
                {
                    SensorType.Power => 600.0,
                    SensorType.Fan => 5000.0,
                    SensorType.Voltage => 36.0,
                    _ => throw new ArgumentOutOfRangeException(nameof(sensor), sensor.Type, null),
                };
                Assert.True(sensor.Value <= upperBound, $"{sensor.Key}={sensor.Value} exceeds {upperBound}");
            }
        }
    }

    [Fact]
    public async Task ReadAsync_ContainsZeroAndHighValueEdgeCases()
    {
        var sensors = await new FakeHardwareCollector().ReadAsync();

        // Edge cases: at least one zero value (idle fan / inactive port), one high value
        // (GPU core power in the hundreds of watts) and one negative temperature
        // (cold-region motherboard sensor).
        Assert.Contains(sensors, s => s.Value == 0.0);
        Assert.Contains(sensors, s => s.Type == SensorType.Power && s.Value >= 200.0);
        Assert.Contains(sensors, s => s.Type == SensorType.Temperature && s.Value < 0.0);
    }

    [Fact]
    public async Task ReadAsync_ValuesVarySlightlyBetweenReads()
    {
        var collector = new FakeHardwareCollector();

        var first = await collector.ReadAsync();
        var second = await collector.ReadAsync();

        Assert.NotEqual(first.Select(s => s.Value), second.Select(s => s.Value));
    }

    [Fact]
    public async Task ReadAsync_SameSeed_SameValueSequence_Reproducible()
    {
        const int seed = 1234;

        var firstReads = await ReadAllAsync(new FakeHardwareCollector(seed), reads: 3);
        var secondReads = await ReadAllAsync(new FakeHardwareCollector(seed), reads: 3);

        Assert.Equal(firstReads.Select(s => (s.Key, s.Value)), secondReads.Select(s => (s.Key, s.Value)));
    }

    [Fact]
    public async Task ReadAsync_DefaultCtor_UsesDefaultSeed()
    {
        var defaultReads = await new FakeHardwareCollector().ReadAsync();
        var seededReads = await new FakeHardwareCollector(FakeHardwareCollector.DefaultSeed).ReadAsync();

        Assert.Equal(defaultReads.Select(s => (s.Key, s.Value)), seededReads.Select(s => (s.Key, s.Value)));
    }

    [Fact]
    public async Task ReadAsync_DifferentSeed_DifferentValues()
    {
        var a = await new FakeHardwareCollector(seed: 1).ReadAsync();
        var b = await new FakeHardwareCollector(seed: 2).ReadAsync();

        Assert.NotEqual(a.Select(s => s.Value), b.Select(s => s.Value));
    }

    [Fact]
    public async Task ReadAsync_CanceledToken_Throws()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => new FakeHardwareCollector().ReadAsync(cts.Token));
    }

    [Fact]
    public async Task ReadAsync_ReturnsIndependentSnapshots()
    {
        var collector = new FakeHardwareCollector();

        var first = await collector.ReadAsync();
        var second = await collector.ReadAsync();

        Assert.NotSame(first, second);
        Assert.Equal(first.Select(s => s.Key), second.Select(s => s.Key));
    }
}
