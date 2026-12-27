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

    public void Dispose()
    {
        try
        {
            Directory.Delete(RootPath, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: never fail a test because of cleanup. UnauthorizedAccessException
            // covers directories whose permissions a test deliberately tightened.
        }
    }
}
