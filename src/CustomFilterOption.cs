namespace CCC.CompositionApi.CustomFiltering;

/// <summary>
/// One option from the CCC_Options JSON. The client receives only the value and label;
/// the stored SQL condition is applied on the server after selection validation.
/// </summary>
public sealed class CustomFilterOption
{
    /// <summary>SQL condition, optionally containing %UserID%; processed by CustomDynamicFilter.BuildClause.</summary>
    public string Clause { get; init; } = string.Empty;
    /// <summary>Label placed in Options[].Display in the datamodel.</summary>
    public string DisplayName { get; init; } = string.Empty;
    /// <summary>Unique, case-sensitive option identifier without a comma, used in the URL value.</summary>
    public string ParameterValue { get; init; } = string.Empty;
}
