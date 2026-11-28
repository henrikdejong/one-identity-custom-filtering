using NLog;
using QBM.CompositionApi.ApiManager;
using QBM.CompositionApi.Definition;
using QBM.CompositionApi.Handling;

namespace CCC.CompositionApi.CustomFiltering;

/// <summary>
/// Extends OOTB parameter validation with custom names from the configuration visible to the user.
/// Preserves standard validation and rejects unknown or hidden names before the query is executed.
/// </summary>
internal sealed class CustomFilterParameterValidator : IRequestValidator
{
    private const string UnknownParameterCode = "ApiServer0030";
    private static readonly Logger Logger = LogManager.GetLogger("Custom Filtering");
    private readonly IRequestValidator _original;
    private readonly CustomFilterEndpoint _endpoint;

    /// <summary>Keeps the original validator so that its checks remain active.</summary>
    internal CustomFilterParameterValidator(IRequestValidator original, CustomFilterEndpoint endpoint)
    {
        _original = original;
        _endpoint = endpoint;
    }

    public string Name => "CustomFiltering.ParameterValidator";

    /// <summary>
    /// Replaces only the known OOTB parameter validator with a wrapper.
    /// Preserves other validators and their order; check the type name during product upgrades.
    /// </summary>
    internal static void Install(IMethod method, CustomFilterEndpoint endpoint)
    {
        var validators = method.Settings.Validators;
        if (validators.OfType<CustomFilterParameterValidator>().Any()) return;
        var replacement = validators.Select(validator =>
            validator.GetType().Assembly == typeof(IRequestValidator).Assembly &&
            validator.GetType().FullName == "QBM.CompositionApi.ApiManager.ParameterValidator"
                ? (IRequestValidator)new CustomFilterParameterValidator(validator, endpoint)
                : validator).ToArray();
        validators.Clear();
        foreach (var validator in replacement) validators.Add(validator);
    }

    /// <summary>
    /// Reassesses only unknown parameter names for GET on the base read route.
    /// For additional names, loads the visible configuration through the endpoint handler and caches.
    /// </summary>
    public async Task<IEnumerable<ValidationError>> ValidateAsync(IRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // Value checks for native parameters continue to come from One Identity.
        var errors = (await _original.ValidateAsync(request, ct).ConfigureAwait(false)).ToArray();
        if (!string.Equals(request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(request.Route.Url, _endpoint.Endpoint, StringComparison.Ordinal))
            return errors;

        var unknown = request.Context.Request.Query.Keys
            .Except(request.Route.GetParameters(request.HttpMethod).Select(parameter => parameter.Name)).ToArray();
        // Ordinary requests need no configuration read, not even a session cache lookup.
        if (unknown.Length == 0) return errors;
        var visible = await _endpoint.GetVisibleParameterNamesAsync(request, ct).ConfigureAwait(false);
        // This flag must be set before One Identity potentially selects a cached response.
        if (unknown.Any(visible.Contains)) _endpoint.BypassResponseCache(request);
        // Preserve the OOTB comparison for native names; custom names are case-insensitive.
        var undefined = unknown.Where(name => !visible.Contains(name)).ToArray();
        // Replace only ApiServer0030. An invalid native value therefore remains an error.
        var result = errors.Where(error => error.ErrorCode != UnknownParameterCode).ToList();
        if (undefined.Length != 0)
        {
            result.Add(new ValidationError(UnknownParameterCode, string.Join(", ", undefined)));
            Logger.Warn("CustomFiltering: Rejected {ParameterCount} unknown or unavailable query parameters for endpoint {Endpoint} during validation.",
                undefined.Length, _endpoint.Endpoint);
        }
        else
            Logger.Debug("CustomFiltering: Accepted user-visible custom query parameters for endpoint {Endpoint} during validation.", _endpoint.Endpoint);
        return result;
    }
}
