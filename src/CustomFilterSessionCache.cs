using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using NLog;
using QBM.CompositionApi.Handling;
using VI.DB.Entities;

namespace CCC.CompositionApi.CustomFiltering;

/// <summary>
/// Stores configuration snapshots for five minutes per authenticated session, login group, API project, and endpoint.
/// Empty results are also shared between requests; database reads continue to use request.Session.
/// </summary>
/// <remarks>
/// This is a process-local configuration cache, not the OOTB response cache.
/// The injectable clock makes the fixed expiration time testable without real waiting.
/// </remarks>
internal sealed class CustomFilterSessionCache(TimeProvider clock)
{
    internal static readonly CustomFilterSessionCache Shared = new(TimeProvider.System);
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private static readonly Logger Logger = LogManager.GetLogger("Custom Filtering");
    // SessionAuthDb reuses ISession within a login and replaces it when signing in again.
    // Use the session object, not just the person UID; weak keys do not keep closed sessions alive themselves.
    private readonly ConditionalWeakTable<ISession, ConcurrentDictionary<CacheKey, Entry>> _sessions = new();

    /// <summary>Further partitions entries within one ISession by login group, project, and endpoint.</summary>
    private readonly record struct CacheKey(string Group, string Project, string Endpoint);

    /// <summary>Contains the read-only filter list and the monotonic timestamp when loading completed successfully.</summary>
    private sealed record Snapshot(IReadOnlyList<CustomFilter> Filters, long LoadedAt);

    /// <summary>Shares one loading task and remembers which request controls cancellation of that load.</summary>
    private sealed class Entry(Func<Task<Snapshot>> load, CancellationToken ownerCancellation)
    {
        internal readonly Lazy<Task<Snapshot>> Pending = new(load, LazyThreadSafetyMode.ExecutionAndPublication);
        internal readonly CancellationToken OwnerCancellation = ownerCancellation;
    }

    /// <summary>
    /// Reuses a valid snapshot or starts/shares a load using the authenticated session.
    /// Cache hits do not extend validity; after expiration, data is reloaded on demand.
    /// A failed refresh returns an error, not stale data or an artificial empty list.
    /// </summary>
    internal async Task<IReadOnlyList<CustomFilter>> LoadAsync(IRequest request, string endpoint,
        Func<ISession, CancellationToken, Task<IReadOnlyList<CustomFilter>>> load, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var session = request.Session ?? throw new InvalidOperationException("Custom filters require an authenticated user session.");
        var key = new CacheKey(request.SessionGroup?.Id ?? "", request.MethodSet?.AppId ?? "", endpoint);
        var entries = _sessions.GetValue(session, _ => new());

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (entries.TryGetValue(key, out var existing) && existing.Pending.IsValueCreated)
            {
                var pending = existing.Pending.Value;
                var expired = pending.IsCompletedSuccessfully &&
                    clock.GetElapsedTime(pending.Result.LoadedAt) >= Lifetime;
                if (expired || pending.IsFaulted || pending.IsCanceled)
                {
                    // Remove only the observed entry, not a replacement inserted concurrently.
                    entries.TryRemove(new KeyValuePair<CacheKey, Entry>(key, existing));
                    if (expired) Logger.Debug("CustomFiltering: Session cache expired for endpoint {Endpoint}.", endpoint);
                    continue;
                }
            }

            // Lazy prevents duplicate database reads when multiple requests try to create an entry at the same time.
            var candidate = new Entry(async () =>
            {
                Logger.Debug("CustomFiltering: Session cache miss for endpoint {Endpoint}; loading through the current user session.", endpoint);
                try
                {
                    // On a miss, the flow proceeds here to the endpoint-specific CustomFilterRepository loader.
                    var filters = await load(session, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    // Start the five minutes only after successful loading, even when there are zero visible records.
                    // The list is read-only; the underlying configuration objects are not deep-copied.
                    var snapshot = new Snapshot(Array.AsReadOnly(filters.ToArray()), clock.GetTimestamp());
                    Logger.Info("CustomFiltering: Cached {FilterCount} filter records for endpoint {Endpoint} for {CacheSeconds} seconds in the current user session.",
                        snapshot.Filters.Count, endpoint, Lifetime.TotalSeconds);
                    return snapshot;
                }
                catch (OperationCanceledException)
                {
                    Logger.Debug("CustomFiltering: Session cache load cancelled for endpoint {Endpoint}; no result cached.", endpoint);
                    throw;
                }
                catch (Exception error)
                {
                    Logger.Error(error, "CustomFiltering: Session cache load failed for endpoint {Endpoint}; no result cached.", endpoint);
                    throw;
                }
            }, ct);
            var entry = entries.GetOrAdd(key, candidate);
            if (!ReferenceEquals(entry, candidate))
                Logger.Debug("CustomFiltering: Session cache hit or shared load for endpoint {Endpoint}.", endpoint);

            var task = entry.Pending.Value;
            try
            {
                // A waiting request can stop using its own token without cancelling the shared task.
                return (await task.WaitAsync(ct).ConfigureAwait(false)).Filters;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && entry.OwnerCancellation.IsCancellationRequested)
            {
                // The owner of the shared read was cancelled; this still-active request tries again.
                entries.TryRemove(new KeyValuePair<CacheKey, Entry>(key, entry));
            }
            catch
            {
                // Remove a failed/cancelled loading task, but not a task still running for other requests.
                if (task.IsFaulted || task.IsCanceled)
                    entries.TryRemove(new KeyValuePair<CacheKey, Entry>(key, entry));
                throw;
            }
        }
    }
}
