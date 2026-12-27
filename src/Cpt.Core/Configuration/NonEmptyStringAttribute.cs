using System.ComponentModel.DataAnnotations;

namespace Cpt.Core.Configuration;

/// <summary>
/// Validates that a string property is neither null nor whitespace.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false)]
public sealed class NonEmptyStringAttribute : ValidationAttribute
{
    public NonEmptyStringAttribute()
        : base("The field {0} must not be empty.")
    {
    }

    public override bool IsValid(object? value) =>
        value is string text && !string.IsNullOrWhiteSpace(text);
}
