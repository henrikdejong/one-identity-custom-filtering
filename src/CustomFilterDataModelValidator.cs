using QBM.CompositionApi.ApiManager;
using QBM.CompositionApi.Handling;

namespace CCC.CompositionApi.CustomFiltering;

/// <summary>
/// Checks visible filter groups before One Identity selects a cached datamodel response.
/// This allows a new filter to be discovered after an earlier empty result once the configuration cache expires.
/// </summary>
internal sealed class CustomFilterDataModelValidator(CustomFilterEndpoint endpoint) : IRequestValidator
{
    public string Name => "CustomFiltering.DataModelCache";

    /// <summary>
    /// Bypasses the response cache for visible groups with options; otherwise preserves the OOTB cache.
    /// Returns no validation errors of its own, but does propagate configuration/read errors.
    /// </summary>
    public async Task<IEnumerable<ValidationError>> ValidateAsync(IRequest request, CancellationToken ct = default)
    {
        if (string.Equals(request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) &&
            (await endpoint.GetVisibleParameterNamesAsync(request, ct).ConfigureAwait(false)).Count != 0)
            endpoint.BypassResponseCache(request);
        return [];
    }
}
