using Cpt.Collectors.Linux;
using Cpt.Tests.Configuration;

namespace Cpt.Tests.Collectors.Linux;

/// <summary>
/// Builds a fixture sysfs tree in a temp directory (ticket #3 acceptance path: tests never
/// touch the real <c>/sys</c>). Paths are given with '/' separators and translated to the
/// platform separator, so the fixtures — and therefore the tests — also run on Windows CI.
/// <para>
/// <b>Windows limitation (review C1, verified on the CI):</b> some RAPL sysfs names contain
/// ':' (<c>intel-rapl:0</c>, <c>amd_rapl:0</c>) — reserved in Win32 paths, and NOT rescuable
/// by the <c>\\?\</c> extended-length prefix either (the colon is the NT object manager's
/// stream separator; <c>Directory.CreateDirectory</c> throws IOException even with the
/// prefix). Tests needing such names are marked <see cref="ColonNameFactAttribute"/> and
/// skip on Windows; everything else (hwmon/GPU fixtures, RAPL layout logic on the ubuntu
/// leg) runs on every platform.
/// </para>
/// </summary>
internal sealed class SysFsFixture : IDisposable
{
    private readonly TempDirectory _tempDirectory = new();

    /// <summary>The fixture root — pass to <see cref="SysFsReader"/> as the sysfs root.</summary>
    public string RootPath => _tempDirectory.RootPath;

    /// <summary>A <see cref="SysFsReader"/> rooted at the fixture tree.</summary>
    public SysFsReader Reader => new(RootPath);

    /// <summary>Writes a file (creating parent directories) at the '/'-separated relative path.</summary>
    public void WriteFile(string relativePath, string content)
    {
        var path = Path.Combine(new[] { RootPath }.Concat(relativePath.Split('/')).ToArray());
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    public void Dispose() => _tempDirectory.Dispose();
}
