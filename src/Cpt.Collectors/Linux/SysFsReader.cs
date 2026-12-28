namespace Cpt.Collectors.Linux;

/// <summary>
/// Read-only view of the sysfs tree (ticket #3): the single seam through which the Linux
/// collectors touch the filesystem. All paths are <b>relative</b> to <see cref="Root"/>
/// (e.g. <c>class/hwmon/hwmon0/name</c>); '/' separators are accepted everywhere and
/// translated to the platform separator, so fixture trees work on Windows CI too.
/// <para>
/// <b>Defensive by contract:</b> every method degrades to <c>null</c>/<c>false</c> when a
/// file or directory is missing or unreadable (e.g. root-only RAPL counters) — it never
/// throws. Callers decide how to report the skip (Debug log, once per condition); see the
/// collectors for the logging policy. This class is deliberately silent itself.
/// </para>
/// <para>
/// Testability: tests point <see cref="Root"/> at a fixture sysfs tree built in a temp
/// directory instead of the real <c>/sys</c> (see the Linux collector tests).
/// </para>
/// </summary>
public sealed class SysFsReader
{
    /// <summary>Default sysfs mount point.</summary>
    public const string DefaultRoot = "/sys";

    private readonly string _root;

    /// <param name="root">
    /// Sysfs root directory. <c>null</c>/whitespace selects <see cref="DefaultRoot"/>.
    /// </param>
    public SysFsReader(string? root = null)
    {
        _root = string.IsNullOrWhiteSpace(root) ? DefaultRoot : root;
    }

    /// <summary>The root all relative paths are resolved against.</summary>
    public string Root => _root;

    /// <summary>
    /// Reads a file as UTF-8 text (raw content — callers trim). Returns <c>null</c> when the
    /// file is missing or unreadable (permissions, I/O error); never throws.
    /// </summary>
    public string? ReadFileText(string relativePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(relativePath);

        try
        {
            return File.ReadAllText(Resolve(relativePath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Lists the immediate entries (file/directory/symlink names, <b>not</b> full paths) of a
    /// directory, sorted ordinally for a stable enumeration order. Returns <c>null</c> when the
    /// directory is missing or unreadable; never throws. An existing but empty directory yields
    /// an empty list (distinct from <c>null</c>).
    /// </summary>
    public string[]? ListDirectory(string relativePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(relativePath);

        try
        {
            var names = Directory.GetFileSystemEntries(Resolve(relativePath))
                .Select(Path.GetFileName)
                .Where(name => name is not null)
                .Select(name => name!)
                .ToArray();
            Array.Sort(names, StringComparer.Ordinal);
            return names;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a file exists at the relative path. Existence checks do not require read
    /// permission, so this distinguishes "missing" from "present but unreadable"
    /// (<see cref="ReadFileText"/> then returns <c>null</c> for the latter).
    /// </summary>
    public bool FileExists(string relativePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(relativePath);

        try
        {
            return File.Exists(Resolve(relativePath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private string Resolve(string relativePath) =>
        Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));
}
