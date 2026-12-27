namespace Cpt.Tests.Configuration;

/// <summary>
/// Creates an isolated temporary directory so tests never touch the real home folder.
/// The directory is deleted when disposed.
/// </summary>
internal sealed class TempDirectory : IDisposable
{
    public string RootPath { get; }

    public TempDirectory()
    {
        RootPath = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            $"cpt-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(RootPath);
    }

    public string Combine(params string[] parts) =>
        System.IO.Path.Combine(new[] { RootPath }.Concat(parts).ToArray());

    public void Dispose()
    {
        try
        {
            Directory.Delete(RootPath, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: never fail a test because of cleanup.
        }
    }
}
