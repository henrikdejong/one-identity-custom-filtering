using CCC.CompositionApi.CustomFiltering;
using NLog;
using NLog.Config;
using NLog.Targets;
using QBM.CompositionApi.Definition;
using QBM.CompositionApi.Handling;
using QBM.CompositionApi.Session;
using VI.DB.Entities;

internal static class SessionCacheTests
{
    public static async Task RunAsync()
    {
        var original = LogManager.Configuration;
        var target = new MemoryTarget("session-cache") { Layout = "${logger}|${level}|${message}" };
        var logging = new LoggingConfiguration();
        logging.AddRule(LogLevel.Trace, LogLevel.Fatal, target, "Custom Filtering");
        LogManager.Configuration = logging;
        try
        {
            await ExpiryAndIsolationAsync();
            await ConcurrentLoadsAndCancellationAsync();
            await FailuresAsync();
            LogManager.Flush();
            FilterTests.Check(target.Logs.Any(line => line.Contains("Custom Filtering|Info|CustomFiltering: Cached 0 filter records")) &&
                target.Logs.Any(line => line.Contains("Session cache hit or shared load")) &&
                target.Logs.Any(line => line.Contains("Session cache expired")) &&
                target.Logs.Any(line => line.Contains("Session cache load failed")),
                "Custom Filtering logs cache fills including empty results, hits, expiration and failures");
        }
        finally { LogManager.Configuration = original; }
    }

    private static async Task ExpiryAndIsolationAsync()
    {
        var clock = new ManualClock();
        var cache = new CustomFilterSessionCache(clock);
        var session = DynamicFilterTests.Session("same-user");
        var reads = 0;
        IReadOnlyList<CustomFilter> rows = [FilterTests.Make("old")];
        Task<IReadOnlyList<CustomFilter>> Load(ISession received, CancellationToken ct)
        {
            FilterTests.Check(ReferenceEquals(received, session), "cache misses use the exact authenticated session");
            reads++;
            return Task.FromResult(rows);
        }
        var first = await cache.LoadAsync(Request(session), "itshop/requests", Load, default);
        clock.Advance(TimeSpan.FromMinutes(4));
        rows = [FilterTests.Make("new")];
        var hit = await cache.LoadAsync(Request(session), "itshop/requests", Load, default);
        FilterTests.Check(ReferenceEquals(first, hit) && hit.Single().RecordUid == "old" && reads == 1,
            "separate HTTP requests reuse a successful session snapshot before expiration");
        clock.Advance(TimeSpan.FromMinutes(1));
        var refreshed = await cache.LoadAsync(Request(session), "itshop/requests", Load, default);
        FilterTests.Check(refreshed.Single().RecordUid == "new" && reads == 2,
            "the entry expires at exactly five minutes; a hit does not extend its lifetime");

        rows = [];
        await cache.LoadAsync(Request(session), "other/endpoint", Load, default);
        rows = [FilterTests.Make("new-after-empty", endpoint: "other/endpoint")];
        FilterTests.Check((await cache.LoadAsync(Request(session), "other/endpoint", Load, default)).Count == 0 && reads == 3,
            "an empty result is cached independently per endpoint");
        clock.Advance(TimeSpan.FromMinutes(5));
        FilterTests.Check((await cache.LoadAsync(Request(session), "other/endpoint", Load, default)).Count == 1 && reads == 4,
            "an empty entry expires and discovers a newly added database filter");

        await cache.LoadAsync(Request(session, "another-login"), "other/endpoint", Load, default);
        await cache.LoadAsync(Request(session, project: "another-project"), "other/endpoint", Load, default);
        FilterTests.Check(reads == 6, "login groups and API projects do not share entries even with the same database-session object");
        session = DynamicFilterTests.Session("same-user");
        await cache.LoadAsync(Request(session), "other/endpoint", Load, default);
        FilterTests.Check(reads == 7, "a new authenticated session for the same person does not inherit the old cache");
    }

    private static async Task ConcurrentLoadsAndCancellationAsync()
    {
        var clock = new ManualClock();
        var cache = new CustomFilterSessionCache(clock);
        var session = DynamicFilterTests.Session("alice");
        var release = new TaskCompletionSource<IReadOnlyList<CustomFilter>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        Task<IReadOnlyList<CustomFilter>> Load(ISession _, CancellationToken ct)
        {
            Interlocked.Increment(ref reads);
            return release.Task.WaitAsync(ct);
        }
        var owner = cache.LoadAsync(Request(session), "itshop/requests", Load, default);
        var waiters = Enumerable.Range(0, 12)
            .Select(_ => cache.LoadAsync(Request(session), "itshop/requests", Load, default)).ToArray();
        using var cancelledWaiter = new CancellationTokenSource();
        var cancelled = cache.LoadAsync(Request(session), "itshop/requests", Load, cancelledWaiter.Token);
        cancelledWaiter.Cancel();
        await DynamicFilterTests.ExpectAsync<OperationCanceledException>(() => cancelled,
            "a waiting HTTP request can cancel independently");
        clock.Advance(TimeSpan.FromMinutes(4));
        release.SetResult([FilterTests.Make("shared")]);
        var results = await Task.WhenAll(waiters.Prepend(owner));
        FilterTests.Check(reads == 1 && results.All(result => ReferenceEquals(result, results[0])),
            "concurrent HTTP requests share one database read and one snapshot");
        clock.Advance(TimeSpan.FromMinutes(1));
        await cache.LoadAsync(Request(session), "itshop/requests", Load, default);
        FilterTests.Check(reads == 1, "five-minute validity starts after a successful load completes");

        using var ownerCancellation = new CancellationTokenSource();
        var cancellationReads = 0;
        async Task<IReadOnlyList<CustomFilter>> LoadWithCancelledOwner(ISession _, CancellationToken ct)
        {
            if (Interlocked.Increment(ref cancellationReads) == 1)
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return [FilterTests.Make("recovered")];
        }
        var cancelledOwner = cache.LoadAsync(Request(session), "cancel/owner", LoadWithCancelledOwner, ownerCancellation.Token);
        var survivor = cache.LoadAsync(Request(session), "cancel/owner", LoadWithCancelledOwner, default);
        ownerCancellation.Cancel();
        await DynamicFilterTests.ExpectAsync<OperationCanceledException>(() => cancelledOwner,
            "cancelling the load owner cancels its own request");
        FilterTests.Check((await survivor).Single().RecordUid == "recovered" && cancellationReads == 2,
            "a live waiting request retries when another request cancelled the shared load");
        await cache.LoadAsync(Request(session), "cancel/owner", LoadWithCancelledOwner, default);
        FilterTests.Check(cancellationReads == 2, "the successful retry is cached, not the cancellation");
    }

    private static async Task FailuresAsync()
    {
        var clock = new ManualClock();
        var cache = new CustomFilterSessionCache(clock);
        var session = DynamicFilterTests.Session("alice");
        var reads = 0;
        var fail = false;
        Task<IReadOnlyList<CustomFilter>> Load(ISession _, CancellationToken ct)
        {
            reads++;
            if (fail) throw new UnauthorizedAccessException("Test failure");
            return Task.FromResult<IReadOnlyList<CustomFilter>>([FilterTests.Make("success")]);
        }
        await cache.LoadAsync(Request(session), "itshop/requests", Load, default);
        clock.Advance(TimeSpan.FromMinutes(5));
        fail = true;
        await DynamicFilterTests.ExpectAsync<UnauthorizedAccessException>(() =>
            cache.LoadAsync(Request(session), "itshop/requests", Load, default),
            "a failed refresh propagates its error instead of returning expired filters or an empty result");
        fail = false;
        await cache.LoadAsync(Request(session), "itshop/requests", Load, default);
        FilterTests.Check(reads == 3, "the next HTTP request retries a failed load immediately");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await DynamicFilterTests.ExpectAsync<OperationCanceledException>(() =>
            cache.LoadAsync(Request(session), "new/endpoint", Load, cancellation.Token),
            "a pre-cancelled request does not load configuration");
        FilterTests.Check(reads == 3, "pre-cancelled requests do not create a cache entry or database read");
    }

    private static IRequest Request(ISession session, string group = "login-one", string project = "portal")
    {
        var sessionGroup = RepositoryTests.Stub<ISessionGroup>.Create((member, _) =>
            member.Name == "get_Id" ? group : throw new NotSupportedException(member.Name));
        var methodSet = RepositoryTests.Stub<IMethodSet>.Create((member, _) =>
            member.Name == "get_AppId" ? project : throw new NotSupportedException(member.Name));
        return RepositoryTests.Stub<IRequest>.Create((member, _) => member.Name switch
        {
            "get_Session" => session,
            "get_SessionGroup" => sessionGroup,
            "get_MethodSet" => methodSet,
            _ => throw new NotSupportedException(member.Name)
        });
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }
}
