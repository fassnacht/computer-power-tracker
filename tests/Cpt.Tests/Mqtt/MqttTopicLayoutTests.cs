using Cpt.Mqtt;

namespace Cpt.Tests.Mqtt;

/// <summary>
/// Topic layout + hostname sanitization (ticket #4): pure functions, no broker. The host
/// segment must never contain MQTT topic separators/wildcards (<c>/</c>, <c>+</c>, <c>#</c>)
/// or whitespace, and must be lowercase; sensor keys are already topic-safe (Cpt.Core docs).
/// </summary>
public class MqttTopicLayoutTests
{
    [Theory]
    [InlineData("DEV-PC", "dev-pc")]
    [InlineData("MyLaptop", "mylaptop")]
    [InlineData("host.example.com", "host.example.com")]
    public void SanitizeHostSegment_Lowercases_AndKeepsSafeCharacters(string hostname, string expected)
    {
        Assert.Equal(expected, MqttTopicLayout.SanitizeHostSegment(hostname));
    }

    [Theory]
    [InlineData("My Laptop", "my_laptop")]          // whitespace → single '_'
    [InlineData("host/name", "host_name")]          // '/' is a topic separator
    [InlineData("a+b#c", "a_b_c")]                  // '+' and '#' are wildcards
    [InlineData("a  /  b", "a_b")]                  // runs collapse to ONE '_'
    [InlineData("tab\there", "tab_here")]
    [InlineData("  padded  ", "padded")]            // trimmed
    public void SanitizeHostSegment_CollapsesUnsafeRunsToSingleUnderscore(string hostname, string expected)
    {
        Assert.Equal(expected, MqttTopicLayout.SanitizeHostSegment(hostname));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("///")]                             // nothing left after sanitizing
    [InlineData("+++")]
    public void SanitizeHostSegment_EmptyResult_FallsBackToUnknown(string? hostname)
    {
        Assert.Equal(MqttTopicLayout.FallbackHostSegment, MqttTopicLayout.SanitizeHostSegment(hostname));
    }

    [Fact]
    public void SanitizeHostSegment_NeverContainsTopicUnsafeCharacters()
    {
        // Property-style check over a nasty input: the result must be a single safe topic level.
        var sanitized = MqttTopicLayout.SanitizeHostSegment("  Mü /+#+\t host  ");

        Assert.DoesNotContain('/', sanitized);
        Assert.DoesNotContain('+', sanitized);
        Assert.DoesNotContain('#', sanitized);
        Assert.DoesNotContain(' ', sanitized);
        Assert.DoesNotContain('\t', sanitized);
        Assert.Equal(sanitized, sanitized.Trim());
        Assert.Equal(sanitized.ToLowerInvariant(), sanitized);
    }

    [Fact]
    public void NormalizeTopicPrefix_Trims_AndFallsBackWhenEmpty()
    {
        Assert.Equal("cpt", MqttTopicLayout.NormalizeTopicPrefix(""));
        Assert.Equal("cpt", MqttTopicLayout.NormalizeTopicPrefix("   "));
        Assert.Equal("cpt", MqttTopicLayout.NormalizeTopicPrefix(null));
        Assert.Equal("sensors", MqttTopicLayout.NormalizeTopicPrefix("  sensors  "));
    }

    [Fact]
    public void StateTopic_BuildsPrefixHostKeyStateLayout()
    {
        Assert.Equal(
            "cpt/testhost/cpu-0.package_power0/state",
            MqttTopicLayout.StateTopic("cpt", "testhost", "cpu-0.package_power0"));
    }

    [Fact]
    public void StateTopic_EmptyPrefix_FallsBackToCpt()
    {
        Assert.Equal(
            "cpt/testhost/cpu-0.package_power0/state",
            MqttTopicLayout.StateTopic("", "testhost", "cpu-0.package_power0"));
    }

    [Fact]
    public void AvailabilityTopic_BuildsPrefixHostAvailabilityLayout()
    {
        Assert.Equal("cpt/testhost/availability", MqttTopicLayout.AvailabilityTopic("cpt", "testhost"));
        Assert.Equal("home/testhost/availability", MqttTopicLayout.AvailabilityTopic("home", "testhost"));
    }

    [Fact]
    public void StateTopic_EmptySensorKey_Throws()
    {
        Assert.Throws<ArgumentException>(() => MqttTopicLayout.StateTopic("cpt", "testhost", ""));
        Assert.Throws<ArgumentException>(() => MqttTopicLayout.StateTopic("cpt", "testhost", "   "));
    }
}
