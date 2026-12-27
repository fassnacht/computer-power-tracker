using System.ComponentModel.DataAnnotations;

namespace Cpt.Core.Configuration;

/// <summary>
/// Validates that a numeric property is greater than zero. <c>null</c> (unset) is
/// considered valid; only explicit values must be positive.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false)]
public sealed class PositiveNumberAttribute : ValidationAttribute
{
    public PositiveNumberAttribute()
        : base("The field {0} must be greater than zero.")
    {
    }

    public override bool IsValid(object? value) =>
        value is null || (value is double number && number > 0);
}
