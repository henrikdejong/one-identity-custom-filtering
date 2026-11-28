using NLog;
using QBM.CompositionApi.Crud;
using QBM.CompositionApi.Definition;

namespace CCC.CompositionApi.CustomFiltering;

/// <summary>
/// Attaches general handlers to authenticated CRUD read endpoints during API construction.
/// Stores only endpoint handlers, not filter records or other user configuration.
/// </summary>
internal sealed class CustomFilterRegistry
{
    private static readonly Logger Logger = LogManager.GetLogger("Custom Filtering");
    private readonly Dictionary<string, CustomFilterEndpoint> _endpoints = new(StringComparer.Ordinal);

    /// <summary>
    /// Connects a read method to clause construction, parameter validation, and route adaptation.
    /// Connects the corresponding /datamodel to the same endpoint handler.
    /// Repeated application does not install the custom components again.
    /// </summary>
    public void Apply(IMethod method)
    {
        // Anonymous methods must not read configuration under a service session through this plugin.
        if (method.Settings.AllowUnauthenticated || method.Settings.Disabled)
            return;

        var crud = method.GetCrudModel();
        if (crud != null && crud.Operations.HasFlag(CrudOperations.Read))
        {
            if (!_endpoints.TryGetValue(method.Settings.Url, out var endpoint))
            {
                endpoint = new CustomFilterEndpoint(crud);
                _endpoints.Add(method.Settings.Url, endpoint);
            }
            // Query integration: One Identity later asks this provider for additional WhereClauses.
            if (!crud.Read.ClauseProviders.OfType<CustomFilterEndpoint>().Any())
                crud.Read.ClauseProviders.Add(endpoint);
            // Parameter names come from the database only during the request, not in the global route.
            CustomFilterParameterValidator.Install(method, endpoint);
            if (!method.RouteProviders.OfType<CustomFilterRouteProvider>().Any())
                method.RouteProviders.Add(new CustomFilterRouteProvider(endpoint, false));
            Logger.Debug("CustomFiltering: Enabled user-session filtering for endpoint {Endpoint}.", method.Settings.Url);
            return;
        }

        // Only a datamodel belonging to an already connected read endpoint receives our response extension.
        const string suffix = "/datamodel";
        if (method.Settings.Url.EndsWith(suffix, StringComparison.Ordinal) &&
            _endpoints.TryGetValue(method.Settings.Url[..^suffix.Length], out var parent) &&
            !method.RouteProviders.OfType<CustomFilterRouteProvider>().Any())
            method.RouteProviders.Add(new CustomFilterRouteProvider(parent, true));
    }
}
