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
    public void SensorFilterKeys_MatchPocoPropertyNames()
    {
        Assert.Equal(
            AppConfigLoader.KnownSensorFilterKeys.OrderBy(name => name, StringComparer.Ordinal),
            SnakeCasePropertyNames(typeof(SensorFilterOptions)));
    }
}