namespace CCC.CompositionApi.CustomFiltering;

/// <summary>
/// Metadata used by CustomFilterEndpoint to create one CustomDynamicFilter during a request.
/// This record registers nothing globally with the API; the options come from the same user snapshot.
/// </summary>
public sealed record CustomFilterRegistration(
    string MethodName, string UrlParameter, string Title, string Description)
{
    /// <summary>Identifies the original configuration record.</summary>
    public string RecordUid { get; init; } = string.Empty;
}
