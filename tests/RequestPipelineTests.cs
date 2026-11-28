using System.Text.Json;
using System.Web;
using CCC.CompositionApi.CustomFiltering;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using QBM.CompositionApi.ApiManager;
using QBM.CompositionApi.Crud;
using QBM.CompositionApi.Definition;
using QBM.CompositionApi.Dto;
using QBM.CompositionApi.Handling;
using VI.DB.Entities;
using ISession = VI.DB.Entities.ISession;

internal static class RequestPipelineTests
{
    public static async Task RunAsync()
    {
        await CheckUserIsolationAsync();
        await CheckRouteIntegrationAsync();
    }

    private static async Task CheckUserIsolationAsync()
    {
        var method = Method.Define("itshop/requests").FromTable("PersonWantsOrg").EnableRead();
        method.WithParameter("PageSize", typeof(int), "Native parameter");
        var alice = DynamicFilterTests.Session("alice");
        var bob = DynamicFilterTests.Session("bob");
        IReadOnlyList<CustomFilter> aliceRows = [Row("a", "alice_filter", "Alice's filter")];
        IReadOnlyList<CustomFilter> bobRows = [];
        var reads = 0;
        var endpoint = new CustomFilterEndpoint(method.GetCrudModel(), async (session, ct) =>
        {
            Interlocked.Increment(ref reads);
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            if (ReferenceEquals(session, alice)) return aliceRows;
            if (ReferenceEquals(session, bob)) return bobRows;
            throw new InvalidOperationException("No service or unrelated session may read filters.");
        });
        var builtIn = new DataModelFilter { Name = "native_filter", Description = "Native", Options = [] };
        var original = new DataModel { Filters = [builtIn], DefaultConfigId = "native-view", AllowExport = true };
        var result = await Task.WhenAll(
            endpoint.AddToDataModelAsync(original, Request(alice, method), CancellationToken.None),
            endpoint.AddToDataModelAsync(original, Request(bob, method), CancellationToken.None));
        FilterTests.Check(result[0].Filters.Length == 2 && result[0].Filters[1].Name == "alice_filter" &&
            result[0].Filters[1].Description == "Alice's filter (OR)" && result[1].Filters.Length == 1,
            "filter groups, parameter names and titles are visible only to the permitted user");
        FilterTests.Check(result[0].Filters[1].Delimiter == ",", "datamodel enables multiple option selection in the standard frontend");
        FilterTests.Check(original.Filters.Length == 1 && ReferenceEquals(result[0].Filters[0], builtIn) &&
            result.All(model => model.DefaultConfigId == "native-view" && model.AllowExport == true),
            "per-user datamodel preserves native data and never mutates the original response");
        var countBeforeNative = reads;
        var nativeClauses = await endpoint.GetClausesAsync(Request(bob, method, ("PageSize", "20")));
        FilterTests.Check(!nativeClauses.Any() && reads == countBeforeNative,
            "requests with only native parameters do not need the custom configuration table");
        var aliceClauses = await endpoint.GetClausesAsync(Request(alice, method, ("alice_filter", "mine")));
        FilterTests.Check(aliceClauses.Cast<WhereClause>().Single().Where == "UID_PersonOrdered = N'alice'",
            "new database parameter is applied using the caller identity without route registration");
        await DynamicFilterTests.ExpectAsync<HttpException>(() =>
            endpoint.GetClausesAsync(Request(bob, method, ("alice_filter", "mine"))),
            "a hidden filter cannot be used by manually typing its URL parameter", error => error.GetHttpCode() == 400);
        bobRows = [Row("b", "bob_filter", "Bob's filter")];
        bob = DynamicFilterTests.Session("bob");
        var bobModel = await endpoint.AddToDataModelAsync(original, Request(bob, method), CancellationToken.None);
        FilterTests.Check(bobModel.Filters[1].Name == "bob_filter" && bobModel.Filters.All(filter => filter.Name != "alice_filter"),
            "a newly visible filter appears without restarting or changing the shared method");
        aliceRows = [CustomFilterRepository.FromValues("a", "itshop/requests", "renamed", "Changed title", "Description",
            """{"Operator":"AND","Options":[{"ParameterValue":"mine","DisplayName":"Mine","Clause":"UID_PersonOrdered = %UserID%"}]}"""),
            Row("a2", "extra", "Extra filter")];
        alice = DynamicFilterTests.Session("alice");
        var changed = await endpoint.AddToDataModelAsync(original, Request(alice, method), CancellationToken.None);
        FilterTests.Check(changed.Filters.Length == 3 && changed.Filters[1].Name == "renamed" &&
            changed.Filters[1].Description == "Changed title (AND)", "a fresh session loads changed titles, operators and extra filter groups");
        var combined = await endpoint.GetClausesAsync(Request(alice, method, ("renamed", "mine"), ("extra", "mine")));
        FilterTests.Check(combined.Count() == 2, "multiple selected filters produce multiple restricting clauses");
        await DynamicFilterTests.ExpectAsync<HttpException>(() => endpoint.GetClausesAsync(Request(alice, method, ("alice_filter", "mine"))),
            "renamed or removed parameters fail rather than running unfiltered");
        aliceRows = [Row("a", "same", "A"), Row("b", "SAME", "B")];
        alice = DynamicFilterTests.Session("alice");
        await DynamicFilterTests.ExpectAsync<InvalidOperationException>(() =>
            endpoint.AddToDataModelAsync(original, Request(alice, method), CancellationToken.None), "duplicate visible parameters are rejected");
        aliceRows = [Row("a", "PageSize", "Conflict")];
        alice = DynamicFilterTests.Session("alice");
        await DynamicFilterTests.ExpectAsync<InvalidOperationException>(() =>
            endpoint.AddToDataModelAsync(original, Request(alice, method), CancellationToken.None), "native parameter conflicts are rejected");
        aliceRows = [];
        alice = DynamicFilterTests.Session("alice");
        FilterTests.Check((await endpoint.AddToDataModelAsync(original, Request(alice, method), CancellationToken.None)).Filters.Length == 1,
            "loss of row visibility removes the entire custom filter group");
    }

    private static async Task CheckRouteIntegrationAsync()
    {
        Action<IMethod>? modifier = null;
        var builder = RepositoryTests.Stub<IApiBuilder>.Create((method, args) =>
        {
            if (method.Name == "Modify") { modifier = (Action<IMethod>)args![1]!; return null; }
            throw new InvalidOperationException("Build may not resolve a service connection or register a database callback: " + method.Name);
        });
        new CustomFilterProvider().Build(builder);
        var owner = Method.Define("new/endpoint").FromTable("Person").EnableRead();
        modifier!(owner);
        FilterTests.Check(owner.GetCrudModel().Read.ClauseProviders.OfType<CustomFilterEndpoint>().Count() == 1,
            "Build installs generic handlers without reading any configuration or resolving services");

        // Exercise the real OOTB datamodel route provider. Its generated child must also be decorated.
        owner.GetCrudModel().Read.EnableDataModelApi = true;
        var providerType = typeof(JsonResponseBuilder).Assembly.GetType("QBM.CompositionApi.Crud.DataModelRouteProvider", true)!;
        var provider = (IRouteProvider)Activator.CreateInstance(providerType, owner.GetCrudModel())!;
        IMethod? child = null;
        var parentContext = RepositoryTests.Stub<IMethodValidationContext>.Create((member, args) =>
        {
            if (member.Name == "AddMethodAsync")
            {
                child = (IMethod)args![0]!;
                modifier(child);
                return Task.FromResult(Context(child, []));
            }
            throw new NotSupportedException(member.Name);
        });
        await provider.CreateRoutesAsync(parentContext);
        FilterTests.Check(child != null && child.RouteProviders.OfType<CustomFilterRouteProvider>().Count() == 1,
            "the real OOTB generated datamodel method receives the per-user response decorator");
        var realRoutes = new List<IMethodRoute>();
        var realContext = Context(child!, realRoutes);
        foreach (var routeProvider in child!.RouteProviders)
            await routeProvider.CreateRoutesAsync(realContext);
        FilterTests.Check(realRoutes.Single().HttpMethods["GET"].ResponseBuilderSelector.GetType().Name == "UserDataModelResponseBuilder",
            "executing the real OOTB child route providers wraps the GET datamodel response");

        // A reusable original response checks that the decorator creates a fresh model per request.
        var alice = DynamicFilterTests.Session("alice");
        var bob = DynamicFilterTests.Session("bob");
        var endpoint = new CustomFilterEndpoint(owner.GetCrudModel(), (session, _) =>
            Task.FromResult<IReadOnlyList<CustomFilter>>(ReferenceEquals(session, alice)
                ? [Row("new", "database_parameter", "From database", "new/endpoint")] : []));
        var original = new DataModel { Filters = [], DefaultConfigId = "preserved" };
        var json = new JsonResponseBuilder((_, _) => Task.FromResult<object>(original))
        {
            OverridingFormatter = new JsonSerializerOptions()
        };
        var route = new MethodRoute(child!.Settings);
        var verb = new MethodRouteVerb(json) { DefaultResultType = typeof(DataModel) };
        route.HttpMethods.Add("GET", verb);
        var context = Context(child, [route]);
        var decorator = new CustomFilterRouteProvider(endpoint, true);
        await decorator.CreateRoutesAsync(context);
        var wrapped = verb.ResponseBuilderSelector;
        await decorator.CreateRoutesAsync(context);
        FilterTests.Check(ReferenceEquals(wrapped, verb.ResponseBuilderSelector), "response decoration is idempotent");
        using var aliceResponse = await ((JsonResponseBuilder)wrapped).WriteAsync(Request(alice, child), CancellationToken.None);
        using var bobResponse = await ((JsonResponseBuilder)wrapped).WriteAsync(Request(bob, child), CancellationToken.None);
        using var aliceJson = JsonDocument.Parse(await aliceResponse.Content.ReadAsStringAsync());
        using var bobJson = JsonDocument.Parse(await bobResponse.Content.ReadAsStringAsync());
        FilterTests.Check(aliceJson.RootElement.GetProperty("Filters").GetArrayLength() == 1 &&
            bobJson.RootElement.GetProperty("Filters").GetArrayLength() == 0 && original.Filters.Length == 0,
            "serialized datamodel responses isolate user filter groups and do not leak between requests");
        FilterTests.Check(!aliceJson.RootElement.ToString().Contains("UID_PersonOrdered"), "datamodel never exposes SQL clauses");
    }

    private static IMethodValidationContext Context(IMethod method, ICollection<IMethodRoute> routes) =>
        RepositoryTests.Stub<IMethodValidationContext>.Create((member, _) => member.Name switch
        {
            "get_Routes" => routes,
            "get_Method" => method,
            _ => throw new NotSupportedException(member.Name)
        });

    private static CustomFilter Row(string uid, string parameter, string title, string endpoint = "itshop/requests") =>
        CustomFilterRepository.FromValues(uid, endpoint, parameter, title, "Description",
            """[{"ParameterValue":"mine","DisplayName":"Mine","Clause":"UID_PersonOrdered = %UserID%"}]""");

    internal static IRequest Request(ISession session, IMethod method, params (string Key, string Value)[] values)
    {
        var parameters = new QueryCollection(values.ToDictionary(pair => pair.Key, pair => new StringValues(pair.Value), StringComparer.OrdinalIgnoreCase));
        var context = new DefaultHttpContext();
        context.Request.Query = parameters;
        context.Request.Method = "GET";
        context.Response.StatusCode = 200;
        var route = new MethodRoute(method.Settings);
        route.HttpMethods.Add("GET", new MethodRouteVerb(new JsonResponseBuilder((_, _) => Task.FromResult<object>(new object()))));
        var settings = RepositoryTests.Stub<IMethodSetSettings>.Create((member, _) =>
            member.Name == "get_ThrowExceptionOnUnknownUrlParameters" ? true : throw new NotSupportedException(member.Name));
        var services = RepositoryTests.Stub<VI.DB.IServices>.Create((member, _) =>
            member.Name == "Resolve" && member.GetGenericArguments().Single() == typeof(IMethodSetSettings)
                ? settings : throw new NotSupportedException(member.Name));
        var methodSet = RepositoryTests.Stub<IMethodSet>.Create((member, _) => member.Name switch
        {
            "get_Services" => services,
            "get_AppId" => "portal",
            _ => throw new NotSupportedException(member.Name)
        });
        return RepositoryTests.Stub<IRequest>.Create((member, _) => member.Name switch
        {
            "get_Session" => session,
            "get_Parameters" => parameters,
            "get_Route" => route,
            "get_Context" => context,
            "get_HttpMethod" => context.Request.Method,
            "get_MethodSet" => methodSet,
            "get_SessionGroup" => null,
            _ => throw new NotSupportedException(member.Name)
        });
    }
}
