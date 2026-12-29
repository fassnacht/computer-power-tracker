using System.Reflection;
using Cpt.Host;

namespace Cpt.Tests;

/// <summary>
/// The <c>--version</c> value source (ticket #98): the host assembly's
/// InformationalVersion — the SAME attribute <c>HaDiscoveryPublisher.ReadSwVersion</c>
/// reads for the discovery payload's sw_version. The expectation is DERIVED here, not
/// hardcoded: a literal pin breaks at every version bump (the EndToEndPipelineTests
/// sw_version pin learned exactly that on the v0.6.0 cut).
/// </summary>
public class AppVersionTests
{
    private static string DerivedInformationalVersion()
    {
        var informationalVersion = typeof(AppVersion).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        Assert.False(string.IsNullOrWhiteSpace(informationalVersion), "the build embeds an InformationalVersion");
        return informationalVersion!;
    }

    [Fact]
    public void Version_IsTheHostAssemblyInformationalVersion()
    {
        Assert.Equal(DerivedInformationalVersion(), AppVersion.Version);
    }

    [Fact]
    public void VersionLine_IsProgramNameSpaceVersion()
    {
        Assert.Equal($"computer-power-tracker {DerivedInformationalVersion()}", AppVersion.VersionLine);
    }
}
