namespace Cpt.Core.Filtering;

/// <summary>
/// The hand-rolled glob dialect of <c>collector.sensor_filters.include/exclude</c>
/// (ticket #6) — deliberately minimal, with NO new NuGet dependency (the repo's
/// dependency posture: Cpt.Core carries YamlDotNet for config loading and nothing
/// else; a filter matcher does not justify a package).
/// <para>
/// <b>Dialect:</b> <c>*</c> matches any sequence of characters (including the empty
/// one), <c>?</c> matches exactly one character; every other character is matched
/// literally. Matching is <b>case-sensitive</b> (ordinal) — sensor keys are lowercase
/// by convention (<see cref="Sensors.SensorKeys"/>), so case-insensitive matching
/// would only paper over config typos.
/// </para>
/// <para>
/// <b>No escape syntax</b> — and none is needed: sensor keys can never contain <c>*</c>
/// or <c>?</c> (component keys are <c>[a-z]</c>, the instance index is digits, the role
/// slug is <c>[a-z0-9_]</c>, the separators are <c>-</c> and <c>.</c>), so there is no
/// literal metacharacter to escape. Patterns are matched against the sensor KEY
/// (e.g. <c>cpu-0.package_power0</c>) — the stable, documented identity of a sensor;
/// display names are user/hardware-dependent labels and components are already covered
/// by the level-1 toggles.
/// </para>
/// <para>
/// Patterns are trimmed before use; an empty/whitespace-only pattern is not a valid
/// filter (the pipeline reports it and ignores it — see <see cref="TryNormalize"/>).
/// </para>
/// </summary>
internal static class SensorGlob
{
    /// <summary>
    /// Trims <paramref name="pattern"/> and reports whether a usable pattern remains.
    /// An empty or whitespace-only pattern yields <c>false</c> (the caller treats it as
    /// a malformed configuration entry: warn + ignore, never fatal — ticket #6
    /// tolerance posture).
    /// </summary>
    public static bool TryNormalize(string? pattern, out string normalized)
    {
        normalized = pattern?.Trim() ?? string.Empty;
        return normalized.Length > 0;
    }

    /// <summary>
    /// Matches <paramref name="input"/> against <paramref name="pattern"/> (see the
    /// class remarks for the dialect). Iterative two-pointer algorithm with backtracking
    /// (no recursion, no allocation) — linear-ish for the short patterns sensor filters
    /// use. An empty pattern matches only the empty input (FilterService never passes
    /// one — <see cref="TryNormalize"/> rejects it first).
    /// </summary>
    public static bool Match(string pattern, string input)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(input);

        var patternIndex = 0;
        var inputIndex = 0;
        var starPatternIndex = -1; // pattern position of the last '*' seen (backtrack anchor)
        var starInputIndex = 0;    // how much of the input that '*' has consumed so far

        while (inputIndex < input.Length)
        {
            if (patternIndex < pattern.Length && (pattern[patternIndex] == '?' || pattern[patternIndex] == input[inputIndex]))
            {
                // Literal character or single-character wildcard: advance both cursors.
                patternIndex++;
                inputIndex++;
            }
            else if (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            {
                // '*' matches any run (including empty): remember the anchor, stay put.
                starPatternIndex = patternIndex;
                patternIndex++;
                starInputIndex = inputIndex;
            }
            else if (starPatternIndex >= 0)
            {
                // Mismatch with a '*' on the stack: let the most recent '*' swallow one
                // more input character and retry from just after it (classic backtracking).
                patternIndex = starPatternIndex + 1;
                starInputIndex++;
                inputIndex = starInputIndex;
            }
            else
            {
                return false;
            }
        }

        // The input is exhausted: trailing '*'s may match the empty remainder; any
        // other unconsumed pattern character means no match.
        while (patternIndex < pattern.Length && pattern[patternIndex] == '*')
        {
            patternIndex++;
        }

        return patternIndex == pattern.Length;
    }
}
