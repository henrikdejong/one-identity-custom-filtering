using System.Diagnostics;
using System.Web;
using NLog;
using QBM.CompositionApi.Crud;
using QBM.CompositionApi.Dto;
using QBM.CompositionApi.Handling;
using VI.Base;
using VI.DB;
using VI.DB.Entities;

namespace CCC.CompositionApi.CustomFiltering;

/// <summary>
/// Handles one filter group through the IDynamicFilter contract: provides options and translates selections into SQL.
/// CustomFilterEndpoint creates these instances during requests; they are not in the global DynamicFilters list.
/// </summary>
public sealed class CustomDynamicFilter : IDynamicFilter
{
    private static readonly Logger Logger = LogManager.GetLogger("Custom Filtering");
    private readonly CustomFilterRegistration _registration;
    private readonly Func<ISession, CancellationToken, Task<IReadOnlyList<CustomFilter>>> _load;

    public string UrlParameterName => _registration.UrlParameter;
    public string Description => _registration.Description;
    public MultiLanguageStringData Title { get; }
    /// <summary>Allows multiple selections in one URL value; the AND/OR operator comes from the record.</summary>
    public string Delimiter => ",";

    /// <summary>Sets up an endpoint-specific repository loader; the constructor itself does not read configuration.</summary>
    public CustomDynamicFilter(CustomFilterRegistration registration)
        : this(registration, (session, ct) => CustomFilterRepository.LoadAsync(session, registration.MethodName, ct))
    {
    }

    /// <summary>Uses a supplied snapshot loader from the endpoint handler or a test loader.</summary>
    internal CustomDynamicFilter(CustomFilterRegistration registration,
        Func<ISession, CancellationToken, Task<IReadOnlyList<CustomFilter>>> load)
    {
        _registration = registration;
        _load = load;
        Title = MultiLanguageStringData.FromWebTranslations(registration.Title);
    }

    /// <summary>
    /// Provides only values and labels for the datamodel, from the configuration visible to this request.
    /// A missing record provides no options; SQL clauses are not projected to the client.
    /// </summary>
    public async Task<IReadOnlyList<DynamicFilterOption>> GetOptionsAsync(
        IRequest request, CancellationToken ct = default)
    {
        var filter = await LoadConfigurationAsync(request, ct).ConfigureAwait(false);
        return filter?.Options.Select(option => new DynamicFilterOption
        {
            Value = option.ParameterValue,
            DisplayName = option.DisplayName
        }).ToArray() ?? [];
    }

    /// <summary>
    /// Validates all comma-separated selections and combines their conditions using the configured AND or OR.
    /// Returns one WhereClause for this group; One Identity combines the separate groups further.
    /// </summary>
    public async Task<IEnumerable<Clause>> GetClausesAsync(
        IRequest request, string value, CancellationToken ct = default)
    {
        // Use the same snapshot as parameter validation, even if the session cache expires in the meantime.
        var filter = await LoadConfigurationAsync(request, ct).ConfigureAwait(false);
        var selected = value.Split(',');
        var available = filter?.Options.ToDictionary(option => option.ParameterValue, StringComparer.Ordinal);
        // One unknown selection invalidates the entire selection. Values are case-sensitive and are not trimmed.
        if (available == null || selected.Any(selection => !available.ContainsKey(selection)))
        {
            Logger.Warn("CustomFiltering: Rejected an unavailable option for endpoint {Endpoint}, parameter {UrlParameter}.",
                _registration.MethodName, UrlParameterName);
            throw new HttpException(400, $"The selected option for '{UrlParameterName}' is not available.");
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            // The client supplies only identifiers. The conditions to execute come from the visible records.
            var clauses = selected.Distinct(StringComparer.Ordinal)
                .Select(selection => BuildClause(request.Session, available[selection].Clause)).ToArray();
            Logger.Trace("CustomFiltering: Building filter clause for record {RecordUid}, endpoint {Endpoint}, parameter {UrlParameter}, {OptionCount} selected options, operator {Operator}.",
                filter!.RecordUid, _registration.MethodName, UrlParameterName, clauses.Length, filter.Operator);
            var separator = filter.Operator == CustomFilterOperator.And ? " AND " : " OR ";
            // Parentheses preserve the meaning of options that already contain AND/OR.
            var combined = clauses.Length == 1 ? clauses[0] :
                "(" + string.Join(separator, clauses.Select(clause => "(" + clause + ")")) + ")";
            // This is the final custom clause for this group, not the full OOTB query with all permission conditions.
            Logger.Info("CustomFiltering: Final custom filter clause for record {RecordUid}, endpoint {Endpoint}, parameter {UrlParameter}, operator {Operator}, selected options {SelectedOptions}: {FilterClause}",
                filter.RecordUid, _registration.MethodName, UrlParameterName,
                filter.Operator == CustomFilterOperator.And ? "AND" : "OR",
                string.Join(",", selected.Distinct(StringComparer.Ordinal)), combined);
            return [new WhereClause(combined)];
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Logger.Info("CustomFiltering: Clause creation cancelled for endpoint {Endpoint}, parameter {UrlParameter}.",
                _registration.MethodName, UrlParameterName);
            throw;
        }
        catch (Exception error)
        {
            Logger.Error(error, "CustomFiltering: Could not build filter clause for record {RecordUid}, endpoint {Endpoint}, parameter {UrlParameter}.",
                filter!.RecordUid, _registration.MethodName, UrlParameterName);
            throw;
        }
    }

    /// <summary>
    /// Finds the unique visible record for the endpoint and parameter in the request snapshot.
    /// The loading message/timing also covers cache use and validation and does not necessarily mean database I/O.
    /// </summary>
    private async Task<CustomFilter?> LoadConfigurationAsync(IRequest request, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        Logger.Debug("CustomFiltering: Loading {TableName} through the current request session for endpoint {Endpoint}, parameter {UrlParameter}.",
            CustomFilterRepository.TableName, _registration.MethodName, UrlParameterName);
        try
        {
            ct.ThrowIfCancellationRequested();
            var filters = await CustomFilterRequestCache.LoadAsync(request, _registration.MethodName, _load, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var matches = filters.Where(filter =>
                string.Equals(filter.MethodName, _registration.MethodName, StringComparison.Ordinal) &&
                string.Equals(filter.UrlParameter, UrlParameterName, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length > 1)
                throw new InvalidOperationException(
                    $"{CustomFilterRepository.TableName}: multiple visible records configure endpoint " +
                    $"'{_registration.MethodName}', parameter '{UrlParameterName}' " +
                    $"(records: {string.Join(", ", matches.Select(filter => filter.RecordUid))}).");

            var match = matches.SingleOrDefault();
            if (match != null)
                ValidateOptions(match);
            Logger.Info("CustomFiltering: Loaded {OptionCount} options from {RecordCount} matching visible records for endpoint {Endpoint}, parameter {UrlParameter}, in {ElapsedMilliseconds} ms.",
                match?.Options.Count ?? 0, matches.Length, _registration.MethodName, UrlParameterName, stopwatch.ElapsedMilliseconds);
            return match;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Logger.Info("CustomFiltering: Configuration loading cancelled for endpoint {Endpoint}, parameter {UrlParameter}.",
                _registration.MethodName, UrlParameterName);
            throw;
        }
        catch (Exception error)
        {
            Logger.Error(error, "CustomFiltering: Configuration loading failed through the current request session for endpoint {Endpoint}, parameter {UrlParameter}.",
                _registration.MethodName, UrlParameterName);
            throw;
        }
    }

    /// <summary>
    /// Checks the operator and option identifiers, required clauses, and the prohibition on commas in values.
    /// Does not validate SQL syntax; an empty option list is allowed and hides the group.
    /// </summary>
    internal static void ValidateOptions(CustomFilter filter)
    {
        if (!Enum.IsDefined(filter.Operator))
            throw new InvalidOperationException($"CCC_CustomFilters record '{filter.RecordUid}': invalid filter operator.");
        var values = new HashSet<string>(StringComparer.Ordinal);
        foreach (var option in filter.Options)
        {
            if (option == null || string.IsNullOrWhiteSpace(option.ParameterValue) ||
                string.IsNullOrWhiteSpace(option.Clause))
                throw new InvalidOperationException(
                    $"CCC_CustomFilters record '{filter.RecordUid}': every CCC_Options entry must specify ParameterValue and Clause.");
            if (option.ParameterValue.Contains(','))
                throw new InvalidOperationException(
                    $"CCC_CustomFilters record '{filter.RecordUid}': ParameterValue cannot contain the multi-select delimiter ','.");
            if (!values.Add(option.ParameterValue))
                throw new InvalidOperationException(
                    $"CCC_CustomFilters record '{filter.RecordUid}': duplicate option ParameterValue '{option.ParameterValue}'.");
        }
    }

    /// <summary>
    /// Replaces %UserID% with the SQL-escaped identity from the authenticated session.
    /// Without an identity, returns 1=0 so that the condition matches no records.
    /// </summary>
    public static string BuildClause(ISession session, string clause)
    {
        var uid = session.User().Uid;
        if (string.IsNullOrEmpty(uid))
        {
            Logger.Debug("CustomFiltering: Request has no user identity; returning a clause that matches no records.");
            return "1=0";
        }

        // The formatter supplies the quotes; the stored placeholder does not need its own quotes.
        var literal = session.SqlFormatter().FormatValue(uid, ValType.String);
        return clause.Replace("%UserID%", literal, StringComparison.Ordinal);
    }
}
