namespace Cpt.Core.Configuration;

/// <summary>
/// The resolution states of a formula part against the sensors a machine actually
/// publishes (ticket #85 — alias visibility; read-only inspection, no warnings):
/// <list type="bullet">
/// <item><description><see cref="MappedPresent"/> — a sensor key is mapped to the
/// part AND that key is among the machine's sensors.</description></item>
/// <item><description><see cref="MappedAbsent"/> — a sensor key is mapped to the
/// part, but the key is NOT among the machine's sensors (a config written for one
/// machine can run on another — a runtime data condition, deliberately NOT a config
/// error; the warn-once channel is #87).</description></item>
/// <item><description><see cref="Unmapped"/> — no sensor key is mapped to the part
/// (what isn't mapped isn't used).</description></item>
/// </list>
/// </summary>
public enum SensorAliasPartState
{
    /// <summary>The part's mapped key is present among the machine's sensors.</summary>
    MappedPresent,

    /// <summary>The part's mapped key is absent — the hardware does not publish it.</summary>
    MappedAbsent,

    /// <summary>No sensor key is mapped to the part.</summary>
    Unmapped,
}

/// <summary>
/// The resolution of ONE formula part against the machine's sensor keys (ticket #85):
/// which sensor key (if any) the alias map maps to the part, and whether that key is
/// present among the sensors the machine publishes.
/// </summary>
/// <param name="Part">The fixed formula part name (one of <see cref="SensorAliases.KnownParts"/>).</param>
/// <param name="MappedKey">The sensor key mapped to the part, or <see langword="null"/> when the part is unmapped.</param>
/// <param name="State">The part's resolution state.</param>
public sealed record SensorAliasPartResolution(string Part, string? MappedKey, SensorAliasPartState State);

/// <summary>
/// Resolves the alias map (ticket #83, YAML section <c>aliases</c>) against the sensor
/// keys a machine actually publishes (ticket #85): for every fixed part
/// (<see cref="SensorAliases.KnownParts"/>) — is its mapped key present, is it absent,
/// or is nothing mapped at all? Pure read-only logic: no warnings, no log side effects
/// (the single warn-once channel for unresolved keys is #87 — the #79
/// no-contradictory-advice discipline). Consumed by <c>--list-sensors</c> today; the
/// formula wire-up (#87) resolves the same way.
/// <para>
/// Expects a config-load-validated alias map (1:1 in both directions — #83).
/// Defensively, if a part were mapped by several keys anyway, the ordinally-first key
/// wins, keeping the result deterministic; an alias value outside
/// <see cref="SensorAliases.KnownParts"/> (a load-time config error, #83) simply
/// matches no part. Zero aliases is a valid state (#83): every part resolves
/// <see cref="SensorAliasPartState.Unmapped"/>.
/// </para>
/// </summary>
public static class SensorAliasResolver
{
    /// <summary>
    /// Resolves every known part against <paramref name="publishedKeys"/>. The result
    /// follows <see cref="SensorAliases.KnownParts"/> order and is deterministic.
    /// </summary>
    /// <param name="aliases">The alias map (sensor key → part name); empty = nothing mapped.</param>
    /// <param name="publishedKeys">The sensor keys the machine actually publishes.</param>
    public static IReadOnlyList<SensorAliasPartResolution> Resolve(
        IReadOnlyDictionary<string, string> aliases,
        IReadOnlyCollection<string> publishedKeys)
    {
        ArgumentNullException.ThrowIfNull(aliases);
        ArgumentNullException.ThrowIfNull(publishedKeys);

        var published = new HashSet<string>(publishedKeys, StringComparer.Ordinal);

        return SensorAliases.KnownParts
            .Select(part => ResolvePart(part, aliases, published))
            .ToList();
    }

    private static SensorAliasPartResolution ResolvePart(
        string part,
        IReadOnlyDictionary<string, string> aliases,
        HashSet<string> published)
    {
        // 1:1 (one part ← one key) is guaranteed by config-load validation (#83); the
        // ordinal ordering keeps the pick deterministic if an unvalidated map reaches here.
        var mappedKey = aliases
            .Where(pair => string.Equals(pair.Value, part, StringComparison.Ordinal))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Key)
            .FirstOrDefault();

        var state = mappedKey is null
            ? SensorAliasPartState.Unmapped
            : published.Contains(mappedKey)
                ? SensorAliasPartState.MappedPresent
                : SensorAliasPartState.MappedAbsent;

        return new SensorAliasPartResolution(part, mappedKey, state);
    }
}
