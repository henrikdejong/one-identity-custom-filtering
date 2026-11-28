using System.Web;
using NLog;
using QBM.CompositionApi.ApiManager;
using QBM.CompositionApi.Crud;
using QBM.CompositionApi.Definition;
using QBM.CompositionApi.Dto;
using QBM.CompositionApi.Handling;
using VI.DB.Entities;

namespace CCC.CompositionApi.CustomFiltering;

/// <summary>
/// Coordinates visible filter groups, datamodel extension, and query clauses for one endpoint.
/// The shared handler stores no user configuration; it comes from the request and session caches.
/// </summary>
internal sealed class CustomFilterEndpoint : IClauseProvider
{
    private static readonly Logger Logger = LogManager.GetLogger("Custom Filtering");
    private readonly object _bypassCacheKey = new();
    private readonly ICrudModel _crud;
    private readonly Func<ISession, CancellationToken, Task<IReadOnlyList<CustomFilter>>> _load;
    private string[] _routeParameters = [];

    internal string Endpoint => _crud.Method.Settings.Url;

    /// <summary>
    /// Binds the repository to the fixed method name; the user session is supplied only when loading.
    /// </summary>
    public CustomFilterEndpoint(ICrudModel crud)
        : this(crud, (session, ct) => CustomFilterRepository.LoadAsync(session, crud.Method.Settings.Url, ct)) { }

    /// <summary>Accepts a replaceable loader, including for tests without a database.</summary>
    internal CustomFilterEndpoint(ICrudModel crud,
        Func<ISession, CancellationToken, Task<IReadOnlyList<CustomFilter>>> load)
    {
        _crud = crud;
        _load = load;
    }

    /// <summary>Captures native names during route construction to distinguish custom parameters later.</summary>
    internal void SetRouteParameters(IEnumerable<IMethodRoute> routes) =>
        _routeParameters = routes.SelectMany(route => route.Parameters).Select(parameter => parameter.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Collects the existing route, method, and filter parameters handled by One Identity itself.</summary>
    private HashSet<string> NativeParameters(IRequest request) =>
        _routeParameters.Concat(_crud.Method.Settings.Parameters.Select(parameter => parameter.Name))
            .Concat(_crud.Read.OptionalClauseProviders.Select(filter => filter.UrlParameterName))
            .Concat(_crud.Read.DynamicFilters.Select(filter => filter.UrlParameterName))
            .Concat(request.Route.Parameters.Select(parameter => parameter.Name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Retrieves the user snapshot through the caches and validates the configuration for this endpoint.
    /// The repository is called through request.Session only when the cache needs to be populated.
    /// </summary>
    private async Task<CustomFilter[]> LoadVisibleAsync(IRequest request, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var rows = await CustomFilterRequestCache.LoadAsync(request, Endpoint, _load, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var filters = rows.Where(filter => string.Equals(filter.MethodName, Endpoint, StringComparison.Ordinal)).ToArray();
            // The same set detects both collisions with OOTB names and duplicate visible custom names.
            var parameters = NativeParameters(request);
            foreach (var filter in filters)
            {
                if (string.IsNullOrWhiteSpace(filter.UrlParameter) ||
                    filter.UrlParameter.Any(character => char.IsWhiteSpace(character) || "&=?#".Contains(character)))
                    throw Invalid(filter, "CCC_UrlParameter must be a valid query parameter name.");
                if (!parameters.Add(filter.UrlParameter))
                    throw Invalid(filter, $"parameter '{filter.UrlParameter}' conflicts with an existing parameter or another visible filter.");
                CustomDynamicFilter.ValidateOptions(filter);
            }
            Logger.Debug("CustomFiltering: Using {FilterCount} visible filters for endpoint {Endpoint} from the current user session snapshot.",
                filters.Length, Endpoint);
            return filters;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Logger.Info("CustomFiltering: User filter loading cancelled for endpoint {Endpoint}.", Endpoint);
            throw;
        }
        catch (Exception error)
        {
            Logger.Error(error, "CustomFiltering: User filter loading failed for endpoint {Endpoint}.", Endpoint);
            throw;
        }
    }

    /// <summary>
    /// Provides the allowed custom names to the validators. A group without options is not offered.
    /// </summary>
    internal async Task<HashSet<string>> GetVisibleParameterNamesAsync(IRequest request, CancellationToken ct) =>
        (await LoadVisibleAsync(request, ct).ConfigureAwait(false))
            .Where(filter => filter.Options.Count != 0)
            .Select(filter => filter.UrlParameter).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Marks only this HTTP request to bypass the OOTB response cache.</summary>
    internal void BypassResponseCache(IRequest request) => request.Context.Items[_bypassCacheKey] = true;

    /// <summary>Lets the route verb wrapper read the marker through the current One Identity request context.</summary>
    internal bool IsResponseCacheBypassed() =>
        RequestScopeContext.Current?.Items.ContainsKey(_bypassCacheKey) == true;

    /// <summary>
    /// Called by UserDataModelResponseBuilder after the OOTB object factory.
    /// Adds visible groups with options while preserving the standard metadata and original response.
    /// </summary>
    internal async Task<DataModel> AddToDataModelAsync(DataModel original, IRequest request, CancellationToken ct)
    {
        var filters = await LoadVisibleAsync(request, ct).ConfigureAwait(false);
        if (filters.Length == 0) return original;
        var existing = original.Filters ?? [];
        var names = existing.Select(filter => filter.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = new List<DataModelFilter>();
        foreach (var filter in filters)
        {
            if (!names.Add(filter.UrlParameter))
                throw Invalid(filter, $"parameter '{filter.UrlParameter}' conflicts with a datamodel filter.");
            // The filter object lives within this flow; do not register user data in Read.DynamicFilters.
            var dynamicFilter = ForThisRequest(filter, filters);
            var options = await dynamicFilter.GetOptionsAsync(request, ct).ConfigureAwait(false);
            if (options.Count == 0) continue;
            // Client metadata only: label, values, and delimiter. SQL clauses remain on the server.
            added.Add(new DataModelFilter
            {
                Name = dynamicFilter.UrlParameterName,
                Description = $"{filter.Title} ({(filter.Operator == CustomFilterOperator.And ? "AND" : "OR")})",
                Delimiter = dynamicFilter.Delimiter,
                Options = options.Select(option => new DataModelFilterOption
                {
                    Value = option.Value,
                    Display = option.DisplayName
                }).ToArray()
            });
        }

        if (added.Count == 0) return original;
        // The original may be reused elsewhere. Create a new datamodel when adding filters.
        return new DataModel
        {
            Properties = original.Properties,
            GroupInfo = original.GroupInfo,
            Configurations = original.Configurations,
            DefaultConfigId = original.DefaultConfigId,
            AllowExport = original.AllowExport,
            Filters = existing.Concat(added).ToArray()
        };
    }

    /// <summary>
    /// IClauseProvider entry point for OOTB query construction: processes only additional parameters.
    /// Lets CustomDynamicFilter validate each selection and return a clause per filter group.
    /// </summary>
    public async Task<IEnumerable<Clause>> GetClausesAsync(IRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var native = NativeParameters(request);
        var requested = request.Parameters.Where(parameter => !native.Contains(parameter.Key)).ToArray();
        // An ordinary GET without custom parameters does not access the configuration cache or table.
        if (requested.Length == 0) return [];

        var filters = await LoadVisibleAsync(request, ct).ConfigureAwait(false);
        var available = filters.ToDictionary(filter => filter.UrlParameter, StringComparer.OrdinalIgnoreCase);
        var clauses = new List<Clause>();
        foreach (var parameter in requested)
        {
            // Validate here as well: a hidden name or repeated query parameter must not bypass a filter.
            // Multiple selections belong in one comma-separated value, not in multiple parameter values.
            if (!available.TryGetValue(parameter.Key, out var filter) || parameter.Value.Count != 1)
            {
                Logger.Warn("CustomFiltering: Rejected an unknown or unavailable filter parameter for endpoint {Endpoint}.", Endpoint);
                throw new HttpException(400, "A requested filter is unavailable or the query parameter is unknown.");
            }
            var value = parameter.Value[0];
            if (string.IsNullOrEmpty(value)) continue;
            // All groups use the same snapshot as the earlier parameter validation for this request.
            clauses.AddRange(await ForThisRequest(filter, filters).GetClausesAsync(request, value, ct).ConfigureAwait(false));
        }
        return clauses;
    }

    /// <summary>
    /// Creates metadata and an IDynamicFilter for one visible record, using the chosen snapshot as its loader.
    /// This is not a global route registration and does not start an independent database read.
    /// </summary>
    private static CustomDynamicFilter ForThisRequest(CustomFilter filter, IReadOnlyList<CustomFilter> snapshot) =>
        new(new CustomFilterRegistration(filter.MethodName, filter.UrlParameter, filter.Title, filter.Description)
        {
            RecordUid = filter.RecordUid
        }, (_, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(snapshot);
        });

    /// <summary>Adds the record UID so that invalid configuration can be located in the database.</summary>
    private static InvalidOperationException Invalid(CustomFilter filter, string message) =>
        new($"CCC_CustomFilters record '{filter.RecordUid}': {message}");
}
