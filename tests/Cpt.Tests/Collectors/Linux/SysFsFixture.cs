using Cpt.Collectors.Linux;
using Cpt.Tests.Configuration;

namespace Cpt.Tests.Collectors.Linux;

/// <summary>
/// Builds a fixture sysfs tree in a temp directory (ticket #3 acceptance path: tests never
/// touch the real <c>/sys</c>). Paths are given with '/' separators and translated to the
/// platform separator, so the fixtures — and therefore the tests — also run on Windows CI.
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