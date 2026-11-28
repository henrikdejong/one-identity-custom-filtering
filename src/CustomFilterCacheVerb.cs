using System.Net;
using QBM.CompositionApi.ApiManager;
using QBM.CompositionApi.Cache;
using QBM.CompositionApi.Definition;

namespace CCC.CompositionApi.CustomFiltering;

/// <summary>
/// Preserves the original route verb and makes only the response cache decision request-dependent.
/// Reads the flag set by one of our validators in the current request context.
/// </summary>
internal sealed class CustomFilterCacheVerb(IRouteVerb original, CustomFilterEndpoint endpoint) : IRouteVerb
{
    /// <summary>
    /// Returns null when bypassing the cache, so One Identity neither retrieves nor stores this response in its cache.
    /// Other requests use the original generator; there is no shared runtime flag.
    /// </summary>
    public ICacheKeyGenerator ResponseCacheKeyGenerator
    {
        get => endpoint.IsResponseCacheBypassed() ? null! : original.ResponseCacheKeyGenerator;
        set => original.ResponseCacheKeyGenerator = value;
    }

    // All other properties remain delegated one-to-one to the original verb.
    public bool EnableCompression { get => original.EnableCompression; set => original.EnableCompression = value; }
    public Type InputType => original.InputType;
    public Type DeserializationInputType => original.DeserializationInputType;
    public IList<RouteVerbRef> EndpointSecurityIdentifiers { get => original.EndpointSecurityIdentifiers; set => original.EndpointSecurityIdentifiers = value; }
    public IDictionary<HttpStatusCode, Type> ResultType => original.ResultType;
    public Type DefaultResultType => original.DefaultResultType;
    public string Description { get => original.Description; set => original.Description = value; }
    public IResponseBuilderSelector ResponseBuilderSelector { get => original.ResponseBuilderSelector; set => original.ResponseBuilderSelector = value; }
    public IClientProperties ClientProperties => original.ClientProperties;
    public IReadOnlyList<IFkCandidateRoute> FkCandidateRoutes => original.FkCandidateRoutes;
    public bool UseMethodParameters { get => original.UseMethodParameters; set => original.UseMethodParameters = value; }
    public string ClientSuffix => original.ClientSuffix;
}
