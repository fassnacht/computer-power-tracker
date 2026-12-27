using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;

namespace Cpt.Core.Configuration;

/// <summary>
/// Validates that a string is one of the known log event levels (case-insensitive).
/// Null or whitespace is invalid: an explicitly empty value is a mistake, consistent
/// with the treatment of <c>mqtt.host</c> and <c>mqtt.client_id</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false)]
public sealed class LogEventLevelAttribute : ValidationAttribute
{
    private static readonly Regex Levels = new(
        "^(verbose|debug|information|warning|error|fatal)$",
        RegexOptions.IgnoreCase);

    public LogEventLevelAttribute()
        : base("The field {0} must be one of the known log event levels.")
    {
    }

    public override bool IsValid(object? value) =>
        value is string text && !string.IsNullOrWhiteSpace(text) && Levels.IsMatch(text);
}