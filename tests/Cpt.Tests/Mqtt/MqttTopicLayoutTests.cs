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

    [Fact]
    public void StateTopic_CalculatedKey_SameLayout_DisjointFromHardware()
    {
        // Ticket #84: calculated keys flow through the SAME state-topic layout — the key is
        // one topic level (the two dots are ordinary characters inside the level), and the
        // grammars are disjoint by construction, so a calculated state topic can never
        // collide with a hardware one (the disjointness argument is pinned in
        // SensorKeysTests.CalculatedKeys_NeverCollideWithTheHardwareGrammar).
        var calculatedTopic = MqttTopicLayout.StateTopic("cpt", "testhost", "calculated.system.overall");
        Assert.Equal("cpt/testhost/calculated.system.overall/state", calculatedTopic);

        // The hardware twins of the same host stay untouched — different topic levels.
        Assert.Equal("cpt/testhost/cpu-0.package_power0/state", MqttTopicLayout.StateTopic("cpt", "testhost", "cpu-0.package_power0"));
        Assert.NotEqual(calculatedTopic, MqttTopicLayout.StateTopic("cpt", "testhost", "cpu-0.package_power0"));

        // A calculated key never injects extra topic levels: the key stays ONE level between
        // host and 'state' (the '/' count proves the layout: prefix/host/key/state).
        Assert.Equal(4, calculatedTopic.Split('/').Length);
        Assert.DoesNotContain('+', calculatedTopic);
        Assert.DoesNotContain('#', calculatedTopic);
    }
}
