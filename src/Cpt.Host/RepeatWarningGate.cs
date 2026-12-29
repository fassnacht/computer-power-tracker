namespace Cpt.Host;

/// <summary>
/// Ticket #19: repeat-aware dedup gate for one family of per-cycle sampling warnings
/// (failed collectors, duplicate sensor keys — since ticket #78 the plausibility
/// guard's zero-episode warnings, and since ticket #87 the formula engine's
/// unresolved-part warnings and the non-finite-result condition). Extends the repo's
/// established dedup
/// pattern — the collectors' <c>WarningOnceLogger</c>/<c>DebugOnceLogger</c> and the
/// sampling worker's filter/estimation diagnostic gates: a lock-guarded condition set, decisions
/// taken under the lock, logging outside it — with the repeat handling the issue asks
/// for:
/// <list type="bullet">
/// <item><description>The FIRST occurrence of a condition key is logged immediately.</description></item>
/// <item><description>Identical repeats are suppressed and counted.</description></item>
/// <item><description>Once the condition has repeated <see cref="FirstRepeatGapCycles"/> cycles it is
/// re-logged with the number of suppressed repeats ("repeated N times"); the gap then
/// doubles per report (exponential backoff), capped at <see cref="MaxRepeatGapCycles"/>
/// cycles — at the minimum 1 s sampling interval a permanently failing collector goes
/// from 60 warnings/min to at most one report per capped gap.</description></item>
/// <item><description>A condition that stops occurring is forgotten, so it re-surfaces
/// with a fresh warning when it returns; a changed condition is a different key and
/// warns on its own immediately (the issue's "re-surfaces when the problem
/// changes/clears").</description></item>
/// </list>
/// Only the sampling loop thread calls <see cref="Process"/> (cycles run sequentially);
/// the lock mirrors the collectors' DebugOnceLogger posture (defensive, cheap).
/// </summary>
/// <typeparam name="TKey">The condition identity — for collector failures the
/// (name, message) tuple, for duplicate keys the joined duplicate-key set, for
/// plausibility-guard episodes the component group (ticket #78), for the formula
/// engine's unresolved parts the (part, state, mapped-key) tuple and for the
/// non-finite result a fixed condition key (ticket #87).</typeparam>
internal sealed class RepeatWarningGate<TKey>
    where TKey : notnull
{
    /// <summary>
    /// Cycles of identical repeats before the first backoff re-report. Also the lower
    /// bound for a re-report's count (≥ 10, so "repeated N times" is always plural).
    /// </summary>
    private const int FirstRepeatGapCycles = 10;

    /// <summary>
    /// Upper bound for the doubling gap: at the minimum 1 s sampling interval a
    /// permanently present condition is re-reported at most about every 85 minutes
    /// (5120 s) — bounded visibility without unbounded growth (and no int overflow
    /// from doubling forever).
    /// </summary>
    private const int MaxRepeatGapCycles = 5120;

    private readonly Dictionary<TKey, ConditionState> _conditions = new();
    private readonly Lock _lock = new();

    /// <summary>
    /// Processes this cycle's condition keys: forgets conditions that stopped occurring,
    /// starts fresh states for new ones and advances the backoff for repeats. Returns
    /// the conditions to log this cycle — first occurrences with a repeat count of 0,
    /// due re-reports with the number of suppressed identical repeats. The caller logs
    /// outside the lock (single loop thread; the lock is the defensive pattern posture).
    /// </summary>
    public IReadOnlyList<(TKey Key, int SuppressedRepeats)> Process(IReadOnlyList<TKey> currentKeys)
    {
        ArgumentNullException.ThrowIfNull(currentKeys);

        var due = new List<(TKey Key, int SuppressedRepeats)>();
        lock (_lock)
        {
            // A condition absent from this cycle has cleared — forget it so a return
            // re-surfaces with a fresh warning instead of inheriting a stale count.
            var current = currentKeys.ToHashSet();
            foreach (var stale in _conditions.Keys.Where(key => !current.Contains(key)).ToList())
            {
                _conditions.Remove(stale);
            }

            foreach (var key in currentKeys.Distinct())
            {
                if (!_conditions.TryGetValue(key, out var state))
                {
                    _conditions[key] = state = new ConditionState();
                    due.Add((key, 0)); // first occurrence: log now
                    continue;
                }

                state.CyclesSinceLastLog++;
                state.SuppressedRepeats++;
                if (state.CyclesSinceLastLog >= state.RepeatGapCycles)
                {
                    due.Add((key, state.SuppressedRepeats));
                    state.CyclesSinceLastLog = 0;
                    state.SuppressedRepeats = 0;
                    state.RepeatGapCycles = Math.Min(state.RepeatGapCycles * 2, MaxRepeatGapCycles);
                }
            }
        }

        return due;
    }

    private sealed class ConditionState
    {
        public int CyclesSinceLastLog;
        public int SuppressedRepeats;
        public int RepeatGapCycles = FirstRepeatGapCycles;
    }
}
