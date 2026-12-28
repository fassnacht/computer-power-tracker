using Cpt.Core.Filtering;

namespace Cpt.Tests.Filtering;

/// <summary>
/// Table-driven tests for the hand-rolled sensor-key glob dialect (ticket #6):
/// <c>*</c> (any run, including empty), <c>?</c> (exactly one character), everything
/// else literal, case-sensitive, no escape syntax. <see cref="SensorGlob"/> is internal
/// (the pipeline's implementation detail) — visible to Cpt.Tests via InternalsVisibleTo.
/// </summary>
public class SensorGlobTests
{
    [Theory]
    // Literals
    [InlineData("cpu-0.tmp0", "cpu-0.tmp0", true)]
    [InlineData("cpu-0.tmp0", "cpu-0.tmp1", false)]
    [InlineData("", "", true)]   // documented edge: an empty pattern matches only the empty input
    [InlineData("", "a", false)] // (FilterService never passes one — TryNormalize rejects it)
    // '*' — any run, including empty
    [InlineData("*", "", true)]
    [InlineData("*", "cpu-0.tmp0", true)]
    [InlineData("cpu-*", "cpu-", true)]           // '*' matches the empty run
    [InlineData("cpu-*", "cpu-0.tmp0", true)]
    [InlineData("cpu-*", "gpu-0.tmp0", false)]    // anchored at the start
    [InlineData("*tmp0", "cpu-0.tmp0", true)]
    [InlineData("*tmp0", "cpu-0.tmp1", false)]
    [InlineData("*power*", "cpu-0.package_power0", true)]
    [InlineData("*power*", "cpu-0.package_temp0", false)] // the literal must be present
    [InlineData("**", "", true)]
    [InlineData("**", "anything", true)]
    [InlineData("a**b", "ab", true)]              // consecutive stars collapse
    [InlineData("a**b", "aaab", true)]
    // '?' — exactly one character
    [InlineData("cpu-?", "cpu-0", true)]
    [InlineData("cpu-?", "cpu-", false)]          // '?' needs a character
    [InlineData("cpu-?", "cpu-00", false)]
    [InlineData("?*", "x", true)]
    [InlineData("?*", "", false)]
    // Mixed / backtracking
    [InlineData("a*b*c", "axbxc", true)]
    [InlineData("a*b*c", "axc", false)]           // the middle 'b' is required
    [InlineData("*.tmp0", "cpu-0.tmp0", true)]
    [InlineData("*.tmp0", "cpu-0.tmp0.extra", false)] // trailing literal must match to the end
    // Case sensitivity (sensor keys are lowercase by convention)
    [InlineData("CPU-*", "cpu-0.tmp0", false)]
    [InlineData("*", "CPU-0.TMP0", true)]
    public void Match_FollowsTheDocumentedDialect(string pattern, string input, bool expected) =>
        Assert.Equal(expected, SensorGlob.Match(pattern, input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t ")]
    public void TryNormalize_RejectsEmptyOrWhitespace(string? pattern)
    {
        Assert.False(SensorGlob.TryNormalize(pattern, out var normalized));
        Assert.Equal("", normalized); // null normalizes to empty, never null
    }

    [Theory]
    [InlineData("  cpu-*  ", "cpu-*")]
    [InlineData("cpu-0.tmp0", "cpu-0.tmp0")]
    public void TryNormalize_TrimsUsablePatterns(string pattern, string expected)
    {
        Assert.True(SensorGlob.TryNormalize(pattern, out var normalized));
        Assert.Equal(expected, normalized);
    }
}