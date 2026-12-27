namespace Cpt.Core.Configuration;

/// <summary>Classification of configuration failures.</summary>
public enum ConfigErrorKind
{
    /// <summary>The resolved path is not a usable file path.</summary>
    InvalidPath,

    /// <summary>An explicitly requested config file does not exist.</summary>
    FileNotFound,

    /// <summary>The config file exists but could not be read.</summary>
    Unreadable,

    /// <summary>The config file is not valid YAML or does not match the schema types.</summary>
    ParseError,

    /// <summary>The config file parsed but contains invalid values.</summary>
    ValidationFailed,
}

/// <summary>
/// Fatal configuration error. The message always names the config file and the problem.
/// </summary>
public sealed class ConfigFileException : Exception
{
    /// <summary>The config file (or path) the failure relates to.</summary>
    public string FilePath { get; }

    /// <summary>What kind of failure occurred.</summary>
    public ConfigErrorKind Kind { get; }

    private ConfigFileException(ConfigErrorKind kind, string filePath, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        FilePath = filePath;
        Kind = kind;
    }

    public static ConfigFileException InvalidPath(string path, Exception innerException) =>
        new(ConfigErrorKind.InvalidPath, path, $"invalid config path '{path}': {innerException.Message}", innerException);

    public static ConfigFileException FileNotFound(string path) =>
        new(ConfigErrorKind.FileNotFound, path, $"config file not found: '{path}'");

    public static ConfigFileException Unreadable(string path, Exception innerException) =>
        new(ConfigErrorKind.Unreadable, path, $"could not read config file '{path}': {innerException.Message}", innerException);

    public static ConfigFileException ParseError(string path, string problem, Exception? innerException = null) =>
        new(ConfigErrorKind.ParseError, path, $"could not parse config file '{path}': {problem}", innerException);

    public static ConfigFileException ValidationFailed(string path, IReadOnlyList<string> errors) =>
        new(
            ConfigErrorKind.ValidationFailed,
            path,
            $"config file '{path}' contains invalid values:{Environment.NewLine}{string.Join(Environment.NewLine, errors.Select(error => $"  - {error}"))}");
}
