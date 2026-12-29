using System.Reflection;
using Cpt.Core.Configuration;
using YamlDotNet.Serialization.NamingConventions;

namespace Cpt.Tests.Configuration;

/// <summary>
/// Schema drift guard (review nit2): the hardcoded known-key tables in
/// <see cref="AppConfigLoader"/> must stay in sync with the option POCOs.
/// Phases 1-7 add keys to both sides; if one side is forgotten, this test fails.
/// The snake_case names are produced with the very naming convention the
/// deserializer uses, so the comparison reflects real binding behavior.
/// </summary>
public class SchemaDriftTests
{
    private static string[] SnakeCasePropertyNames(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(property => UnderscoredNamingConvention.Instance.Apply(property.Name))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

    [Theory]
    [InlineData(typeof(MqttOptions), "mqtt")]
    [InlineData(typeof(CollectorOptions), "collector")]
    [InlineData(typeof(EstimationOptions), "estimation")]
    [InlineData(typeof(PublishOptions), "publish")] // ticket #88
    [InlineData(typeof(LoggingOptions), "logging")]
    public void SectionKeys_MatchPocoPropertyNames(Type sectionType, string sectionName)
    {
        Assert.Equal(
            AppConfigLoader.KnownSectionKeys[sectionName].OrderBy(name => name, StringComparer.Ordinal),
            SnakeCasePropertyNames(sectionType));
    }

    [Fact]
    public void RootSections_MatchAppOptionsPropertyNames()
    {
        Assert.Equal(
            AppConfigLoader.KnownSectionKeys.Keys.OrderBy(name => name, StringComparer.Ordinal),
            SnakeCasePropertyNames(typeof(AppOptions)));
    }

    [Fact]
    public void AliasesSection_IsFreeForm_HasNoFixedSubKeys()
    {
        // Ticket #83: `aliases` is a free-form map (sensor keys → formula parts), not a
        // POCO-backed section — so it has no fixed known sub-keys and no case in
        // SectionKeys_MatchPocoPropertyNames. Its keys are validated by the alias rules
        // (1:1, allowed parts), not by the known-key tables.
        Assert.Empty(AppConfigLoader.KnownSectionKeys["aliases"]);
    }

    [Fact]
    public void SensorFilterKeys_MatchPocoPropertyNames()
    {
        Assert.Equal(
            AppConfigLoader.KnownSensorFilterKeys.OrderBy(name => name, StringComparer.Ordinal),
            SnakeCasePropertyNames(typeof(SensorFilterOptions)));
    }
}