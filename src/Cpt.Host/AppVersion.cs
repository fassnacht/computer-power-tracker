using System.Reflection;

namespace Cpt.Host;

/// <summary>
/// The application version behind <c>--version</c> (ticket #98): the host assembly's
/// <see cref="AssemblyInformationalVersionAttribute"/> — the SAME source the Home Assistant
/// discovery payload reads (<c>HaDiscoveryPublisher.ReadSwVersion</c>), so the CLI answer and
/// the discovery value can never come apart. ReadSwVersion's posture, mirrored exactly:
/// local/CI builds carry the SDK's <c>+&lt;source-revision&gt;</c> suffix (honest, identical to
/// the discovery payload), "0.0.0" only when the attribute is somehow absent. Derived at
/// runtime, never hardcoded — a literal goes stale at every version bump (the v0.5.0
/// incident: the binaries reported 0.4.0 because the bump commit was missed).
/// </summary>
public static class AppVersion
{
    /// <summary>The program name prefix of the <c>--version</c> output line.</summary>
    public const string ProgramName = "computer-power-tracker";

    /// <summary>The informational version of the host assembly (see <see cref="VersionLine"/>).</summary>
    public static string Version { get; } = ReadInformationalVersion();

    /// <summary>The full <c>--version</c> output line: <c>computer-power-tracker &lt;version&gt;</c>.</summary>
    public static string VersionLine => $"{ProgramName} {Version}";

    private static string ReadInformationalVersion()
    {
        var informationalVersion = typeof(AppVersion).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return string.IsNullOrWhiteSpace(informationalVersion) ? "0.0.0" : informationalVersion;
    }
}
