using Cpt.Mqtt;

namespace Cpt.Tests.Mqtt;

/// <summary>
/// Bounded drop-oldest state queue (ticket #4): FIFO order, drop-oldest when full,
/// monotonic drop counter and the wake signaling used by the publisher loop.
/// </summary>
public class BoundedSensorStateQueueTests
{
    private static SensorStateMessage Message(string key) => new($"cpt/host/{key}/state", $"{{\"key\":\"{key}\"}}");

    [Fact]
    public void EnqueueTryDequeue_IsFifo()
    {
        var queue = new BoundedSensorStateQueue(3);
        queue.Enqueue(Message("a"));
        queue.Enqueue(Message("b"));
        queue.Enqueue(Message("c"));

        Assert.Equal(3, queue.Count);
        Assert.True(queue.TryDequeue(out var first));
        Assert.Equal("cpt/host/a/state", first.Topic);
        Assert.True(queue.TryDequeue(out var second));
        Assert.Equal("cpt/host/b/state", second.Topic);
        Assert.True(queue.TryDequeue(out _));
        Assert.False(queue.TryDequeue(out _)); // empty now
        Assert.Equal(0, queue.DroppedCount);
    }

    [Fact]
    public void Enqueue_WhenFull_DropsOldest()
    {
        var queue = new BoundedSensorStateQueue(3);
        for (var i = 0; i < 5; i++)
        {
            queue.Enqueue(Message(i.ToString()));
        }

        Assert.Equal(3, queue.Count);
        Assert.Equal(2, queue.DroppedCount);

        // The NEWEST 3 survived, in order (a, b, c dropped).
        Assert.True(queue.TryDequeue(out var first));
        Assert.Equal("cpt/host/2/state", first.Topic);
        Assert.True(queue.TryDequeue(out var second));
        Assert.Equal("cpt/host/3/state", second.Topic);
        Assert.True(queue.TryDequeue(out var third));
        Assert.Equal("cpt/host/4/state", third.Topic);
    }

    [Fact]
    public void DroppedCount_IsMonotonicAcrossEpisodes()
    {
        var queue = new BoundedSensorStateQueue(1);
        queue.Enqueue(Message("a"));
        queue.Enqueue(Message("b")); // drops a
        queue.Enqueue(Message("c")); // drops b

        Assert.Equal(2, queue.DroppedCount);
        Assert.Equal(1, queue.Count);
    }

    [Fact]
    public async Task Enqueue_WakesWaiterImmediately()
    {
        var queue = new BoundedSensorStateQueue(4);
        var waiter = queue.WaitForSignalAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.False(waiter.IsCompleted);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        queue.Enqueue(Message("a"));
        await waiter; // must complete because of the enqueue — not the 30 s timeout
        stopwatch.Stop();

        Assert.True(stopwatch.ElapsedMilliseconds < 5000, $"the enqueue should wake the waiter promptly (took {stopwatch.ElapsedMilliseconds} ms)");
        Assert.True(queue.TryDequeue(out _));
    }

    [Fact]
    public async Task NotifyWake_WakesWaiterWithoutAnItem()
    {
        var queue = new BoundedSensorStateQueue(4);
        var waiter = queue.WaitForSignalAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        queue.NotifyWake(); // e.g. disconnect detection
        await waiter;
        stopwatch.Stop();

        Assert.True(stopwatch.ElapsedMilliseconds < 5000, $"NotifyWake should wake the waiter promptly (took {stopwatch.ElapsedMilliseconds} ms)");
        Assert.False(queue.TryDequeue(out _)); // nothing was enqueued
    }

    [Fact]
    public async Task WaitForSignal_CompletesOnTimeout_WithoutASignal()
    {
        var queue = new BoundedSensorStateQueue(4);
        var waiter = queue.WaitForSignalAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None);

        // No signal is sent: the wait must still complete via the timeout (no exception),
        // so the publisher loop can re-check its state and keep going.
        var completed = await Task.WhenAny(waiter, Task.Delay(2000));
        Assert.Same(waiter, completed);
        Assert.False(queue.TryDequeue(out _));
    }

    [Fact]
    public void Constructor_NonPositiveCapacity_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedSensorStateQueue(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedSensorStateQueue(-1));
    }

    [Fact]
    public void Enqueue_Null_Throws()
    {
        var queue = new BoundedSensorStateQueue(1);
        Assert.Throws<ArgumentNullException>(() => queue.Enqueue(null!));
    }
}
