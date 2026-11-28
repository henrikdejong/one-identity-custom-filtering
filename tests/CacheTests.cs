using System.Text.Json;
using CCC.CompositionApi.CustomFiltering;
using QBM.CompositionApi.ApiManager;
using QBM.CompositionApi.Cache;
using QBM.CompositionApi.Crud;
using QBM.CompositionApi.Definition;
using QBM.CompositionApi.Dto;
using QBM.CompositionApi.Handling;
using VI.Base;
using ISession = VI.DB.Entities.ISession;

internal static class CacheTests
{
    public static async Task RunAsync()
    {
        await CheckDataRequestsAsync();
        await CheckDataModelAsync();
    }

    private static async Task CheckDataRequestsAsync()
    {
        var method = Method.Define("itshop/requests").FromTable("PersonWantsOrg").EnableRead();
        method.WithParameter("PageSize", typeof(int));
        var session = DynamicFilterTests.Session("alice");
        var reads = 0;
        var renders = 0;
        var endpoint = new CustomFilterEndpoint(method.GetCrudModel(), async (received, ct) =>
        {
            if (!ReferenceEquals(session, received)) throw new Exception("Unexpected session");
            Interlocked.Increment(ref reads);
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            return [FilterTests.Make("visible")];
        });
        CustomFilterParameterValidator.Install(method, endpoint);
        var builder = new JsonResponseBuilder(async (request, ct) => new
        {
            Sequence = Interlocked.Increment(ref renders),
            Clauses = (await endpoint.GetClausesAsync(request, ct)).Count()
        }) { OverridingFormatter = new JsonSerializerOptions() };
        var key = new FixedKey("normal-data");
        var route = Route(method, builder, key);
        await new CustomFilterRouteProvider(endpoint, false).CreateRoutesAsync(Context(method, route));
        var wrapped = route.HttpMethods["GET"];
        FilterTests.Check(ReferenceEquals(wrapped.ResponseCacheKeyGenerator, key),
            "route compilation retains the original response cache key generator");
        using var cache = NewProductCache();

        var first = await SendAsync(method, route, Request(session, method, route, cache, ("PageSize", "20")));
        var second = await SendAsync(method, route, Request(session, method, route, cache, ("PageSize", "20")));
        FilterTests.Check(first == second && renders == 1 && reads == 0,
            "real One Identity response caching serves ordinary requests without configuration reads");
        var filtered = await SendAsync(method, route, Request(session, method, route, cache, ("custom_filter", "mine")));
        var filteredAgain = await SendAsync(method, route, Request(session, method, route, cache, ("custom_filter", "mine")));
        using var filteredJson = JsonDocument.Parse(filtered);
        FilterTests.Check(filtered != first && filtered != filteredAgain && renders == 3 && reads == 1 &&
            filteredJson.RootElement.GetProperty("Clauses").GetInt32() == 1,
            "filtered requests bypass response caching while sharing the session's configuration cache");
        var afterFiltered = await SendAsync(method, route, Request(session, method, route, cache));
        FilterTests.Check(afterFiltered == first && renders == 3 && ReferenceEquals(wrapped.ResponseCacheKeyGenerator, key),
            "filtered requests never overwrite ordinary cached responses or shared route settings");
        var simultaneous = await Task.WhenAll(
            SendAsync(method, route, Request(session, method, route, cache)),
            SendAsync(method, route, Request(session, method, route, cache, ("custom_filter", "mine"))));
        FilterTests.Check(simultaneous[0] == first && simultaneous[1] != first && renders == 4 && reads == 1,
            "simultaneous ordinary and filtered requests keep their cache decisions isolated");

        var concurrentRequest = Request(session, method, route, cache, ("custom_filter", "mine"));
        var beforeConcurrent = reads;
        await Task.WhenAll(endpoint.GetVisibleParameterNamesAsync(concurrentRequest, CancellationToken.None),
            endpoint.GetClausesAsync(concurrentRequest));
        FilterTests.Check(reads == beforeConcurrent, "concurrent consumers in one request reuse the session configuration cache");
    }

    private static async Task CheckDataModelAsync()
    {
        var owner = Method.Define("itshop/requests").FromTable("PersonWantsOrg").EnableRead();
        var method = Method.Define("itshop/requests/datamodel");
        var session = DynamicFilterTests.Session("alice");
        var visible = false;
        var reads = 0;
        var renders = 0;
        var original = new DataModel { Filters = [], DefaultConfigId = "standard" };
        var endpoint = new CustomFilterEndpoint(owner.GetCrudModel(), (_, _) =>
        {
            reads++;
            return Task.FromResult<IReadOnlyList<CustomFilter>>(visible ? [FilterTests.Make("visible")] : []);
        });
        var builder = new JsonResponseBuilder((_, _) =>
        {
            renders++;
            return Task.FromResult<object>(original);
        }) { OverridingFormatter = new JsonSerializerOptions() };
        var key = new FixedKey("normal-model");
        var route = Route(method, builder, key);
        var decorator = new CustomFilterRouteProvider(endpoint, true);
        await decorator.CreateRoutesAsync(Context(method, route));
        await decorator.CreateRoutesAsync(Context(method, route));
        FilterTests.Check(method.Settings.Validators.OfType<CustomFilterDataModelValidator>().Count() == 1,
            "datamodel cache preparation is registered once");
        using var cache = NewProductCache();
        var plain = await SendAsync(method, route, Request(session, method, route, cache));
        visible = true;
        session = DynamicFilterTests.Session("alice");
        var extended = await SendAsync(method, route, Request(session, method, route, cache));
        using var extendedJson = JsonDocument.Parse(extended);
        FilterTests.Check(extendedJson.RootElement.GetProperty("Filters").GetArrayLength() == 1 && reads == 2 && renders == 2,
            "a visible database filter bypasses a previously cached plain datamodel using one request snapshot");
        visible = false;
        session = DynamicFilterTests.Session("alice");
        var hiddenAgain = await SendAsync(method, route, Request(session, method, route, cache));
        FilterTests.Check(hiddenAgain == plain && reads == 3 && renders == 2 && original.Filters.Length == 0,
            "a datamodel without visible database filters retains the standard response and original cache");
    }

    private static MethodRoute Route(IMethod method, JsonResponseBuilder builder, ICacheKeyGenerator key)
    {
        var route = new MethodRoute(method.Settings);
        route.HttpMethods.Add("GET", new MethodRouteVerb(builder) { ResponseCacheKeyGenerator = key });
        return route;
    }

    private static IMethodValidationContext Context(IMethod method, IMethodRoute route) =>
        RepositoryTests.Stub<IMethodValidationContext>.Create((member, _) => member.Name switch
        {
            "get_Routes" => new List<IMethodRoute> { route },
            "get_Method" => method,
            _ => throw new NotSupportedException(member.Name)
        });

    private static IDisposable NewProductCache() => (IDisposable)Activator.CreateInstance(
        typeof(JsonResponseBuilder).Assembly.GetType("QBM.CompositionApi.Cache.ResponseCache", true)!, true)!;

    private static IRequest Request(ISession session, IMethod method, IMethodRoute route, object cache,
        params (string Key, string Value)[] values)
    {
        var original = RequestPipelineTests.Request(session, method, values);
        var resolver = RepositoryTests.Stub<IResolve>.Create((member, _) =>
            member.Name == "Resolve" && member.GetGenericArguments().Single().Name == "IResponseCache"
                ? cache : throw new NotSupportedException(member.Name));
        return RepositoryTests.Stub<IRequest>.Create((member, args) => member.Name switch
        {
            "get_Route" => route,
            "get_Resolver" => resolver,
            _ => member.Invoke(original, args)
        });
    }

    private static async Task<string> SendAsync(IMethod method, IMethodRoute route, IRequest request)
    {
        var previous = RequestScopeContext.Current;
        RequestScopeContext.Current = request.Context;
        try
        {
            // Reproduce MethodRequestHandler's ordering and use its actual cache implementation.
            foreach (var validator in method.Settings.Validators)
                if ((await validator.ValidateAsync(request)).Any()) throw new Exception("Unexpected validation error");
            var verb = route.HttpMethods["GET"];
            var selector = verb.ResponseBuilderSelector;
            if (verb.ResponseCacheKeyGenerator is { } key)
                selector = (IResponseBuilderSelector)Activator.CreateInstance(
                    typeof(JsonResponseBuilder).Assembly.GetType("QBM.CompositionApi.Cache.CachedSelector", true)!, selector, key)!;
            using var response = await selector.Select(request).WriteAsync(request);
            return await response.Content.ReadAsStringAsync();
        }
        finally { RequestScopeContext.Current = previous; }
    }

    private sealed class FixedKey(string key) : ICacheKeyGenerator
    {
        public string BuildCacheKey(Microsoft.AspNetCore.Http.HttpRequest request, string contentType) => key;
    }
}
