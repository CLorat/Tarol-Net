namespace Tarol.Validations;

/// <summary>The <see cref="Tarol.Results.FieldError.Code" /> values produced by the built-in rules.</summary>
/// <remarks>
///     The code names the rule, the field names the path; a code never repeats the path. Limits are in the error's
///     <see cref="Tarol.Results.FieldError.Detail" /> (<c>"3..10"</c>, <c>"0.."</c>, <c>"..100"</c>).
/// </remarks>
public static class ValidationCodes
{
    /// <summary>The value is missing: <see langword="null" />, <c>Id&lt;T&gt;.Empty</c>, <see cref="Guid.Empty" />, or blank for <see cref="NotEmptyAttribute" />.</summary>
    public const string Required = "Required";

    /// <summary>A number outside <see cref="RangeAttribute" />.</summary>
    public const string Range = "Range";

    /// <summary>A text whose length is outside <see cref="LengthAttribute" />.</summary>
    public const string Length = "Length";

    /// <summary>A text that does not match <see cref="PatternAttribute" />, or, with the detail <see cref="ValidationErrors.BudgetDetail" />, whose match timed out or was not run because the input's patterns had spent <see cref="ValidationErrors.PatternBudget" />.</summary>
    public const string Pattern = "Pattern";

    /// <summary>A text that is not an e-mail address (<see cref="EmailAttribute" />).</summary>
    public const string Email = "Email";

    /// <summary>A collection whose number of elements is outside <see cref="CountAttribute" />.</summary>
    public const string Count = "Count";

    /// <summary>A decimal has more digits after the decimal point than <see cref="ScaleAttribute"/> allows; detail: the digits.</summary>
    public const string Scale = "Scale";

    /// <summary>
    ///     A value its type does not have: a number that names no member of an enum (JSON may write an enum as a number). Checked for every
    ///     enum of an input or a value object, except a <c>[Flags]</c> enum.
    /// </summary>
    public const string Format = "Format";
}
