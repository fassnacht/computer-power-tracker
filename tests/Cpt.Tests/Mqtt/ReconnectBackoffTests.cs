using Cpt.Mqtt;

namespace Cpt.Tests.Mqtt;

/// <summary>
/// Reconnect backoff (ticket #4): exponential growth, cap, jitter bounds and reset —
/// all deterministic via the injectable random source (0.5 → jitter factor exactly 1.0).
/// </summary>
public class ReconnectBackoffTests
{
    [Fact]
    public void GetNextDelay_GrowsExponentially_WithoutJitter()
    {
        var backoff = new ReconnectBackoff(
            TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(30), 0.0, random: () => 0.5);

        Assert.Equal(100, backoff.GetNextDelay().TotalMilliseconds, precision: 3); // attempt 0
        Assert.Equal(200, backoff.GetNextDelay().TotalMilliseconds, precision: 3); // attempt 1
        Assert.Equal(400, backoff.GetNextDelay().TotalMilliseconds, precision: 3); // attempt 2
        Assert.Equal(800, backoff.GetNextDelay().TotalMilliseconds, precision: 3); // attempt 3
        Assert.Equal(4, backoff.Attempt);
    }

    [Fact]
    public void GetNextDelay_CapsAtMaxDelay()
    {
        var backoff = new ReconnectBackoff(
            TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(350), 0.0, random: () => 0.5);

        Assert.Equal(100, backoff.GetNextDelay().TotalMilliseconds, precision: 3);
        Assert.Equal(200, backoff.GetNextDelay().TotalMilliseconds, precision: 3);
        Assert.Equal(350, backoff.GetNextDelay().TotalMilliseconds, precision: 3); // 400 capped
        Assert.Equal(350, backoff.GetNextDelay().TotalMilliseconds, precision: 3); // stays capped
    }

    [Fact]
    public void GetNextDelay_JitterStaysWithinBounds()
    {
        // Jitter factor 0.2 → delays land in [0.8 * base, 1.2 * base) (clamped to [0, max]).
        var random = new Random(12345);
        var backoff = new ReconnectBackoff(
            TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(30), 0.2, random.NextDouble);

        for (var attempt = 0; attempt < 20; attempt++)
        {
            var baseTicks = Math.Min(100L * Math.Pow(2, Math.Min(attempt, 11)), 30_000L); // ms base, capped
            var delay = backoff.GetNextDelay();

            Assert.InRange(delay.TotalMilliseconds, baseTicks * 0.8 - 0.001, baseTicks * 1.2 + 0.001);
            Assert.True(delay <= TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public void GetNextDelay_JitterEndpoints_AreExact()
    {
        // random() = 0.0 → factor 1 - jitter; random() → 1.0 → factor 1 + jitter (clamped to max).
        var low = new ReconnectBackoff(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(30), 0.5, () => 0.0);
        var high = new ReconnectBackoff(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(30), 0.5, () => 0.999999);

        Assert.Equal(50, low.GetNextDelay().TotalMilliseconds, precision: 0);   // 100 * 0.5
        Assert.Equal(150, high.GetNextDelay().TotalMilliseconds, precision: 0); // 100 * ~1.5
    }

    [Fact]
    public void Reset_RestartsTheGrowth()
    {
        var backoff = new ReconnectBackoff(
            TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(30), 0.0, random: () => 0.5);

        backoff.GetNextDelay(); // attempt 0 → 100
        backoff.GetNextDelay(); // attempt 1 → 200
        Assert.Equal(400, backoff.GetNextDelay().TotalMilliseconds, precision: 3); // attempt 2 → 400

        backoff.Reset();
        Assert.Equal(0, backoff.Attempt);
        Assert.Equal(100, backoff.GetNextDelay().TotalMilliseconds, precision: 3); // back to initial
    }

    [Fact]
    public void GetNextDelay_NeverNegativeNorAboveMax_EvenWithExtremeRandom()
    {
        foreach (var randomValue in new[] { 0.0, 1.0 - double.Epsilon })
        {
            var backoff = new ReconnectBackoff(
                TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(10), 1.0, () => randomValue);

            for (var i = 0; i < 30; i++)
            {
                var delay = backoff.GetNextDelay();
                Assert.True(delay >= TimeSpan.Zero, $"delay must never be negative (got {delay})");
                Assert.True(delay <= TimeSpan.FromMilliseconds(10), $"delay must never exceed the max (got {delay})");
            }
        }
    }

    [Fact]
    public void Constructor_InvalidArguments_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new ReconnectBackoff(TimeSpan.Zero, TimeSpan.FromSeconds(1), 0.1));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new ReconnectBackoff(TimeSpan.FromSeconds(-1), TimeSpan.FromSeconds(1), 0.1));
        Assert.Throws<ArgumentException>(
            () => new ReconnectBackoff(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1), 0.1));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new ReconnectBackoff(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), -0.1));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new ReconnectBackoff(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), 1.1));
    }
}
