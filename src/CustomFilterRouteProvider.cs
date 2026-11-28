using NLog;
using QBM.CompositionApi.ApiManager;
using QBM.CompositionApi.Definition;
using QBM.CompositionApi.Dto;

namespace CCC.CompositionApi.CustomFiltering;

/// <summary>
/// Adapts the concrete GET routes after One Identity has built them.
/// Manages the response cache and extends the standard /datamodel metadata with user filters.
/// </summary>
internal sealed class CustomFilterRouteProvider : IRouteProvider
{
    private static readonly Logger Logger = LogManager.GetLogger("Custom Filtering");
    private readonly CustomFilterEndpoint _endpoint;
    private readonly bool _isDataModel;

    /// <summary>Creates a route provider for the base read route or its corresponding datamodel.</summary>
    public CustomFilterRouteProvider(CustomFilterEndpoint endpoint, bool isDataModel)
    {
        _endpoint = endpoint;
        _isDataModel = isDataModel;
    }

    /// <summary>
    /// Decorates GET verbs without creating new endpoints or reading filter configuration.
    /// For the datamodel, also installs the check that must run before the response cache decision.
    /// </summary>
    public Task CreateRoutesAsync(IMethodValidationContext context, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // Capture the statically known names to distinguish them from database parameters later.
        if (!_isDataModel) _endpoint.SetRouteParameters(context.Routes);
        if (_isDataModel && !context.Method.Settings.Validators.OfType<CustomFilterDataModelValidator>().Any())
            context.Method.Settings.Validators.Add(new CustomFilterDataModelValidator(_endpoint));
        foreach (var route in context.Routes)
        {
            foreach (var entry in route.HttpMethods.ToArray())
            {
                if (!string.Equals(entry.Key, "GET", StringComparison.OrdinalIgnoreCase)) continue;
                if (!_isDataModel && !string.Equals(route.Url, _endpoint.Endpoint, StringComparison.Ordinal)) continue;
                // The wrapper decides on caching per request; the shared settings remain intact.
                var verb = entry.Value;
                if (verb is not CustomFilterCacheVerb)
                    route.HttpMethods[entry.Key] = new CustomFilterCacheVerb(verb, _endpoint);
                if (!_isDataModel || verb.ResponseBuilderSelector is UserDataModelResponseBuilder) continue;
                if (verb.ResponseBuilderSelector is not JsonResponseBuilder original)
                    throw new InvalidOperationException($"Cannot extend the non-JSON datamodel response for '{_endpoint.Endpoint}'.");
                // Intercept the response object before serialization, not the final JSON text.
                verb.ResponseBuilderSelector = new UserDataModelResponseBuilder(original, _endpoint);
                Logger.Debug("CustomFiltering: Enabled per-user datamodel filter groups for endpoint {Endpoint}.", _endpoint.Endpoint);
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// First lets the OOTB datamodel be created, then adds only the visible custom groups.
    /// Preserves the formatter and content type selection of the original response builder.
    /// </summary>
    private sealed class UserDataModelResponseBuilder : JsonResponseBuilder
    {
        /// <summary>Wraps the original object factory with the extension for this endpoint.</summary>
        public UserDataModelResponseBuilder(JsonResponseBuilder original, CustomFilterEndpoint endpoint)
            : base(async (request, ct) =>
            {
                var result = await original.ObjectFactory(request, ct).ConfigureAwait(false);
                if (result is not DataModel dataModel)
                    throw new InvalidOperationException($"Expected a datamodel response for '{endpoint.Endpoint}'.");
                // Here the standard response enters our user-dependent metadata flow.
                return await endpoint.AddToDataModelAsync(dataModel, request, ct).ConfigureAwait(false);
            })
        {
            OverridingFormatter = original.OverridingFormatter;
            ContentTypeMatcher = original.ContentTypeMatcher;
        }
    }
}
