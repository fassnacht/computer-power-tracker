using Cpt.Collectors;
using Cpt.Core.Sensors;
using Cpt.Host;

namespace Cpt.Tests.Sampling;

/// <summary>
/// The sampling pass (ticket #14): merging collector output in a stable order, the
/// duplicate-key guard shared with --list-sensors, and per-collector failure isolation.
/// </summary>
public class SensorSamplerTests
{
    [Fact]
    public async Task SampleOnceAsync_MergesSensorsInStableKeyOrder()
    {
        // Registration order deliberately opposite of ordinal key order; two collectors.
        var gpu = new StubSensorCollector("gpu", SamplingTestDoubles.Sensor("gpu-0.core_power", ComponentGroup.Gpu, SensorType.Power, 285.0));
        var cpu = new StubSensorCollector("cpu",
            SamplingTestDoubles.Sensor("cpu-0.tmp0", ComponentGroup.Cpu, SensorType.Temperature, 54.0),
            SamplingTestDoubles.Sensor("cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 62.5));

        var outcome = await SensorSampler.SampleOnceAsync([cpu, gpu]);

        Assert.Equal(
            ["cpu-0.package_power0", "cpu-0.tmp0", "gpu-0.core_power"],
            outcome.Sensors.Select(s => s.Key));
        Assert.Empty(outcome.DuplicateKeys);
        Assert.Empty(outcome.FailedCollectors);
    }

    [Fact]
    public async Task SampleOnceAsync_DuplicateKeys_AreDetected_AndSensorsAreKept()
    {
        // Same guard as --list-sensors: duplicates are warned about (via the outcome) but
        // the sensors stay in the merged set.
        var first = new StubSensorCollector("first", SamplingTestDoubles.Sensor("cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 60.0));
        var second = new StubSensorCollector("second",
            SamplingTestDoubles.Sensor("cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 63.0),
            SamplingTestDoubles.Sensor("gpu-0.core_power", ComponentGroup.Gpu, SensorType.Power, 280.0));

        var outcome = await SensorSampler.SampleOnceAsync([first, second]);

        Assert.Equal(["cpu-0.package_power0"], outcome.DuplicateKeys);
        Assert.Equal(3, outcome.Sensors.Count); // both duplicates kept
        Assert.Equal(2, outcome.Sensors.Count(s => s.Key == "cpu-0.package_power0"));
    }

    [Fact]
    public async Task SampleOnceAsync_MultipleDuplicateKeys_AreSortedOrdinally()
    {
        var a = new StubSensorCollector("a",
            SamplingTestDoubles.Sensor("zz-0.x", ComponentGroup.Cpu, SensorType.Power),
            SamplingTestDoubles.Sensor("aa-0.x", ComponentGroup.Cpu, SensorType.Power));
        var b = new StubSensorCollector("b",
            SamplingTestDoubles.Sensor("zz-0.x", ComponentGroup.Cpu, SensorType.Power),
            SamplingTestDoubles.Sensor("aa-0.x", ComponentGroup.Cpu, SensorType.Power));

        var outcome = await SensorSampler.SampleOnceAsync([a, b]);

        Assert.Equal(["aa-0.x", "zz-0.x"], outcome.DuplicateKeys);
    }

    [Fact]
    public async Task SampleOnceAsync_FailingCollector_IsIsolated_AndOthersAreStillRead()
    {
        var failing = new StubSensorCollector("bad", _ => throw new InvalidOperationException("sensor bus exploded"));
        var healthy = new StubSensorCollector("good", SamplingTestDoubles.Sensor("cpu-0.tmp0", ComponentGroup.Cpu, SensorType.Temperature, 54.0));

        var outcome = await SensorSampler.SampleOnceAsync([failing, healthy]);

        var failure = Assert.Single(outcome.FailedCollectors);
        Assert.Equal("bad", failure.Name);
        Assert.Equal("sensor bus exploded", failure.Message);
        Assert.Single(outcome.Sensors); // the healthy collector's sensor survived
        Assert.Equal("cpu-0.tmp0", outcome.Sensors[0].Key);
    }

    [Fact]
    public async Task SampleOnceAsync_CanceledToken_Throws_InsteadOfRecordingAFailure()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var collector = new StubSensorCollector("slow", ct => Task.FromCanceled<IReadOnlyList<HardwareSensor>>(ct));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => SensorSampler.SampleOnceAsync([collector], cts.Token));
    }

    [Fact]
    public async Task SampleOnceAsync_CollectorThrowsCancellation_WithLiveToken_IsRecordedAsFailure()
    {
        // An OCE that is NOT caused by our shutdown token must not be treated as shutdown:
        // record it as a collector failure so the loop keeps running.
        var odd = new StubSensorCollector("odd", _ => throw new OperationCanceledException("collector gave up on its own"));
        var healthy = new StubSensorCollector("good", SamplingTestDoubles.Sensor("cpu-0.tmp0", ComponentGroup.Cpu, SensorType.Temperature));

        var outcome = await SensorSampler.SampleOnceAsync([odd, healthy]);

        Assert.Equal("odd", Assert.Single(outcome.FailedCollectors).Name);
        Assert.Single(outcome.Sensors);
    }

    [Fact]
    public async Task SampleOnceAsync_NoCollectors_EmptyOutcome()
    {
        var outcome = await SensorSampler.SampleOnceAsync([]);

        Assert.Empty(outcome.Sensors);
        Assert.Empty(outcome.DuplicateKeys);
        Assert.Empty(outcome.FailedCollectors);
    }

    [Fact]
    public async Task SampleOnceAsync_NullCollectors_Throws()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => SensorSampler.SampleOnceAsync(null!));
    }

    [Fact]
    public void FindDuplicateKeys_NoDuplicates_Empty()
    {
        var sensors = new[]
        {
            SamplingTestDoubles.Sensor("cpu-0.tmp0", ComponentGroup.Cpu, SensorType.Temperature),
            SamplingTestDoubles.Sensor("gpu-0.core_power", ComponentGroup.Gpu, SensorType.Power),
        };

        Assert.Empty(SensorSampler.FindDuplicateKeys(sensors));
    }
}
