using System.Text.Json;
using NLog;
using VI.Base;
using VI.DB;
using VI.DB.Entities;

namespace CCC.CompositionApi.CustomFiltering;

/// <summary>
/// Reads and parses CCC_CustomFilters through the supplied One Identity user session.
/// Owns no connection or service account; the object layer applies the session's permissions.
/// </summary>
internal static class CustomFilterRepository
{
    internal const string TableName = "CCC_CustomFilters";
    private static readonly Logger Logger = LogManager.GetLogger("Custom Filtering");

    /// <summary>Loads all visible active records; the normal endpoint flow uses the targeted overload.</summary>
    public static Task<IReadOnlyList<CustomFilter>> LoadAsync(
        ISession session, CancellationToken cancellationToken) => LoadAsync(session, null, cancellationToken);

    /// <summary>
    /// Performs the permission check and collection query when the cache needs to be populated.
    /// Limits the query to the endpoint, if supplied, and converts visible rows into filter models.
    /// </summary>
    internal static async Task<IReadOnlyList<CustomFilter>> LoadAsync(
        ISession session, string? endpoint, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var permissions = await session.Permissions().GetPermissionsAsync(
            TableName, cancellationToken).ConfigureAwait(false);
        Logger.Debug("CustomFiltering: Effective table read permission for {TableName}: {CanSee}.",
            TableName, permissions.CanSee);
        // No table read permission means no custom filters. This valid empty result may be cached.
        if (!permissions.CanSee)
        {
            Logger.Debug("CustomFiltering: The current user has no read permission on {TableName}; no custom filters are available.", TableName);
            return [];
        }

        Logger.Debug("CustomFiltering: Reading active records from {TableName} for endpoint {Endpoint}.", TableName, endpoint);
        var where = "XMarkedForDeletion = 0 OR XMarkedForDeletion IS NULL";
        if (endpoint != null)
        {
            var sql = session.SqlFormatter();
            // Filter by endpoint in the database itself; the formatter safely incorporates the value.
            where = sql.AndRelation(where, sql.Comparison("CCC_EndPoint", endpoint, ValType.String));
        }
        Query query = Query.From(TableName)
            .Where(where)
            .OrderBy("UID_CCC_CustomFilters")
            .Select("UID_CCC_CustomFilters", "CCC_EndPoint", "CCC_UrlParameter",
                "CCC_Title", "CCC_Description", "CCC_Options");

        // The actual configuration read, under the same session as the authenticated request.
        var rows = await session.Source().GetCollectionAsync(
            query, EntityCollectionLoadType.BulkReadOnly, cancellationToken).ConfigureAwait(false);
        Logger.Debug("CustomFiltering: Read {RecordCount} active records from {TableName}.", rows.Count, TableName);

        // Check the endpoint before parsing JSON so that another endpoint cannot cause a parsing error.
        // This trimming does not correct a value that was already excluded by the earlier database condition.
        return rows.Where(row => endpoint == null || string.Equals(
            row.GetValue("CCC_EndPoint").String?.Trim().Trim('/'), endpoint, StringComparison.Ordinal))
            .Select(row => FromValues(
            row.GetValue("UID_CCC_CustomFilters").String,
            row.GetValue("CCC_EndPoint").String,
            row.GetValue("CCC_UrlParameter").String,
            row.GetValue("CCC_Title").String,
            row.GetValue("CCC_Description").String,
            row.GetValue("CCC_Options").String)).ToArray();
    }

    /// <summary>
    /// Maps the columns and parses an options array (OR by default) or an object with Operator and Options.
    /// Validation of option contents and names follows in CustomFilterEndpoint and CustomDynamicFilter.
    /// </summary>
    internal static CustomFilter FromValues(string uid, string endpoint, string urlParameter,
        string title, string description, string optionsJson)
    {
        List<CustomFilterOption>? options;
        // Preserve compatibility with existing records that contain only a JSON array.
        var combination = CustomFilterOperator.Or;
        try
        {
            using var document = JsonDocument.Parse(optionsJson);
            var root = document.RootElement;
            var optionsElement = root;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (!root.TryGetProperty("Operator", out var operatorElement) ||
                    operatorElement.ValueKind != JsonValueKind.String)
                    throw new JsonException("Operator must be OR or AND.");
                combination = operatorElement.GetString()?.Trim().ToUpperInvariant() switch
                {
                    "OR" => CustomFilterOperator.Or,
                    "AND" => CustomFilterOperator.And,
                    _ => throw new JsonException("Operator must be OR or AND.")
                };
                if (!root.TryGetProperty("Options", out optionsElement))
                    throw new JsonException("Options must be an array.");
            }
            if (optionsElement.ValueKind != JsonValueKind.Array)
                throw new JsonException("Options must be an array.");
            options = optionsElement.Deserialize<List<CustomFilterOption>>();
        }
        catch (Exception error) when (error is JsonException or ArgumentNullException)
        {
            throw new InvalidOperationException(
                $"{TableName} record '{uid}': CCC_Options must be an options array or an object with Operator (OR/AND) and an Options array.", error);
        }

        if (options == null)
            throw new InvalidOperationException($"{TableName} record '{uid}': CCC_Options cannot be JSON null; use [].");

        var filter = new CustomFilter
        {
            RecordUid = uid,
            MethodName = endpoint?.Trim().Trim('/') ?? string.Empty,
            UrlParameter = urlParameter?.Trim() ?? string.Empty,
            Title = title ?? string.Empty,
            Description = description ?? string.Empty,
            Operator = combination,
            Options = options
        };
        Logger.Debug("CustomFiltering: Loaded record {RecordUid} for endpoint {Endpoint}, parameter {UrlParameter}, with {OptionCount} options and operator {Operator}.",
            filter.RecordUid, filter.MethodName, filter.UrlParameter, filter.Options.Count, filter.Operator);
        return filter;
    }
}
