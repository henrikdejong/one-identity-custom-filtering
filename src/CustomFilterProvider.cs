using System.Diagnostics;
using NLog;
using QBM.CompositionApi.Crud;
using QBM.CompositionApi.Definition;
using QER.CompositionApi.Portal;

namespace CCC.CompositionApi.CustomFiltering;

/// <summary>
/// Entry point of the plugin when the Portal API project is built.
/// Registers general handlers; user configuration is read only during requests.
/// </summary>
/// <remarks>
/// Reading order: Build -> CustomFilterRegistry.Apply -> CustomFilterRouteProvider.
/// The full architecture is described in developmentmanual.md in the project directory.
/// </remarks>
public sealed class CustomFilterProvider : IApiProviderFor<PortalApiProject>, IApiProvider
{
    private static readonly Logger Logger = LogManager.GetLogger("Custom Filtering");

    /// <summary>
    /// Lets the registry extend existing CRUD methods and generated datamodel methods.
    /// Does not read CCC_CustomFilters here: the authenticated session is available only during a request.
    /// </summary>
    public void Build(IApiBuilder builder)
    {
        //Debugger.Launch();

        Logger.Info("CustomFiltering: Enabling request-scoped filters. All configuration will be read through the authenticated user session.");
        var registry = new CustomFilterRegistry();
        // Datamodel methods generated later by One Identity also pass through this modifier.
        // Apply then determines whether the method is actually a suitable read route.
        builder.Modify(method => method.GetCrudModel() != null ||
                method.Settings.Url.EndsWith("/datamodel", StringComparison.Ordinal),
            registry.Apply, "User-session custom filters");
    }
}
