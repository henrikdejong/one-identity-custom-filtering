namespace CCC.CompositionApi.CustomFiltering;

/// <summary>
/// One parsed, visible record from CCC_CustomFilters: a filter group with metadata, an operator, and options.
/// Shared in configuration snapshots; treat the option collection as immutable as well.
/// </summary>
public sealed class CustomFilter
{
    /// <summary>UID_CCC_CustomFilters, used for logging and locating configuration errors.</summary>
    public string RecordUid { get; init; } = string.Empty;
    /// <summary>CCC_EndPoint: the exact relative method name, without a portal prefix or surrounding slashes.</summary>
    public string MethodName { get; init; } = string.Empty;
    /// <summary>CCC_UrlParameter: the query parameter the client uses to select options from this group.</summary>
    public string UrlParameter { get; init; } = string.Empty;
    /// <summary>CCC_Description: the internal description for the filter contract.</summary>
    public string Description { get; init; } = string.Empty;
    /// <summary>CCC_Title: the datamodel extension appends the visible AND/OR indicator to this.</summary>
    public string Title { get; init; } = string.Empty;
    /// <summary>Combination within this group; One Identity combines separate groups using AND.</summary>
    public CustomFilterOperator Operator { get; init; } = CustomFilterOperator.Or;
    /// <summary>Options from CCC_Options. An empty list does not produce a visible datamodel group.</summary>
    public IReadOnlyList<CustomFilterOption> Options { get; init; } = [];
}

/// <summary>Determines how multiple selected options from the same configuration record are combined.</summary>
public enum CustomFilterOperator
{
    /// <summary>At least one selected condition must be true; also the default for legacy JSON arrays.</summary>
    Or,
    /// <summary>All selected conditions must be true.</summary>
    And
}
