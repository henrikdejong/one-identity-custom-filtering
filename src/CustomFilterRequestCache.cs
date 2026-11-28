using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using QBM.CompositionApi.Handling;
using VI.DB.Entities;

namespace CCC.CompositionApi.CustomFiltering;

/// <summary>
/// Associates one configuration snapshot per endpoint with an IRequest.
/// Parameter validation, the datamodel, and clause construction therefore keep using the same data,
/// even if the underlying five-minute cache expires during the request.
/// </summary>
internal static class CustomFilterRequestCache
{
    // The weak request key prevents this cache from keeping completed requests alive itself.
    private static readonly ConditionalWeakTable<IRequest,
        ConcurrentDictionary<string, Lazy<Task<IReadOnlyList<CustomFilter>>>>> Requests = new();

    /// <summary>
    /// Selects the snapshot through the session cache on first use and shares that task within this request.
    /// The session cache determines whether the supplied loader actually needs to access the database.
    /// </summary>
    internal static Task<IReadOnlyList<CustomFilter>> LoadAsync(IRequest request, string endpoint,
        Func<ISession, CancellationToken, Task<IReadOnlyList<CustomFilter>>> load, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var entries = Requests.GetValue(request, _ => new(StringComparer.Ordinal));
        // Only the first loader for this request/endpoint combination is executed.
        var snapshot = entries.GetOrAdd(endpoint, _ => new Lazy<Task<IReadOnlyList<CustomFilter>>>(
            () => CustomFilterSessionCache.Shared.LoadAsync(request, endpoint, load, ct), LazyThreadSafetyMode.ExecutionAndPublication));
        return snapshot.Value.WaitAsync(ct);
    }
}
