namespace Cpt.Mqtt;

/// <summary>
/// Bounded FIFO queue of sensor state messages for the MQTT publisher (ticket #4): while
/// the broker is unreachable, sampling cycles keep enqueueing; when the queue is full the
/// OLDEST states are dropped (for live power tracking the newest readings matter most).
/// Producers (the sampling loop) never block; the publisher wakes on every enqueue via
/// <see cref="WaitForSignalAsync"/> (plus <see cref="NotifyWake"/> for disconnect detection
/// and a bounded idle poll as a safety net).
/// </summary>
public sealed class BoundedSensorStateQueue
{
    private readonly object _gate = new();
    private readonly Queue<SensorStateMessage> _items = new();
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
    private long _droppedCount;

    /// <param name="capacity">Maximum number of buffered states; must be positive.</param>
    public BoundedSensorStateQueue(int capacity)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "The state queue capacity must be positive.");
        }

        Capacity = capacity;
    }

    /// <summary>Maximum number of buffered states.</summary>
    public int Capacity { get; }

    /// <summary>Number of currently buffered states (thread-safe snapshot).</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _items.Count;
            }
        }
    }

    /// <summary>Total number of states dropped because the queue was full (monotonic).</summary>
    public long DroppedCount => Interlocked.Read(ref _droppedCount);

    /// <summary>
    /// Adds <paramref name="message"/>; drops the oldest buffered state when the queue is
    /// full. Never blocks.
    /// </summary>
    public void Enqueue(SensorStateMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        lock (_gate)
        {
            if (_items.Count >= Capacity)
            {
                _items.Dequeue(); // drop oldest
                Interlocked.Increment(ref _droppedCount);
            }

            _items.Enqueue(message);
        }

        // Wake one waiting publisher loop. Over-signalling is harmless: the drain loop
        // re-checks emptiness (TryDequeue) before it waits again.
        _signal.Release();
    }

    /// <summary>Removes and returns the oldest state; <c>false</c> when the queue is empty.</summary>
    public bool TryDequeue(out SensorStateMessage message)
    {
        lock (_gate)
        {
            if (_items.Count == 0)
            {
                message = null!;
                return false;
            }

            message = _items.Dequeue();
            return true;
        }
    }

    /// <summary>
    /// Waits until <see cref="Enqueue"/> or <see cref="NotifyWake"/> signals or the timeout
    /// elapses (the task then simply completes — callers re-check their state and loop);
    /// <paramref name="cancellationToken"/> cancellation throws
    /// <see cref="OperationCanceledException"/>.
    /// </summary>
    public Task WaitForSignalAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        _signal.WaitAsync(timeout, cancellationToken);

    /// <summary>Wakes a waiting loop without adding an item (used for disconnect detection).</summary>
    public void NotifyWake() => _signal.Release();
}
